# Runs in the test server. "bridge" passes the questions of Guardkeep to trial.py over this program's input and output, so no port has to be opened.
# Otherwise it uses the dashboard: "fresh" forgets everything, "wait RULE" waits for a problem, "ask TEXT" asks.
import glob, http.cookiejar, http.server, json, os, re, shutil, subprocess, sys, threading, time, urllib.request

opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


def call(path, body=None):
    request = urllib.request.Request('http://127.0.0.1:5088/api' + path, None if body is None else json.dumps(body).encode(), {'Content-Type': 'application/json'})
    text = opener.open(request, timeout=60).read()
    return json.loads(text) if text else None


def login():
    call('/login', {'token': open('/var/lib/guardkeep/dashboard-token').read().strip()})


def until(seen, seconds, what):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if value := seen():
                return value
        except OSError:
            pass
        time.sleep(1)
    sys.exit(f'It did not happen within {seconds} seconds: {what}')


def bridge():
    waiting, lock = {}, threading.Lock()

    class Model(http.server.BaseHTTPRequestHandler):
        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
            answered = threading.Event()
            with lock:
                number = len(waiting)
                waiting[number] = [answered, None]
                print(json.dumps({'number': number, 'body': body}), flush=True)
            answered.wait()
            text = json.dumps(waiting[number][1]['body']).encode()
            try:
                self.send_response(waiting[number][1]['status'])
                self.send_header('Content-Length', str(len(text)))
                self.end_headers()
                self.wfile.write(text)
            except OSError:
                pass  # Guardkeep was restarted meanwhile.

        def log_message(self, *arguments):
            pass

    threading.Thread(target=http.server.ThreadingHTTPServer(('127.0.0.1', 9999), Model).serve_forever, daemon=True).start()
    for line in sys.stdin:
        answer = json.loads(line)
        waiting[answer['number']][1] = answer
        waiting[answer['number']][0].set()


def fresh():
    services = ['guardkeep.service', 'guardkeep-helper.service', 'guardkeep-helper.socket']
    subprocess.run(['systemctl', 'stop', *services], check=True)
    for folder in ('/var/lib/guardkeep', '/var/lib/guardkeep-helper'):
        for name in ('incidents.json', 'memory.json', 'timeline', 'audit.jsonl'):
            path = os.path.join(folder, name)
            shutil.rmtree(path) if os.path.isdir(path) else os.path.exists(path) and os.remove(path)
    for log in ('access.log', 'error.log'):
        open('/var/log/nginx/' + log, 'w').close()
    # The database would still tell of the wrong password of an earlier problem.
    for log in glob.glob('/var/lib/docker/containers/*/*-json.log'):
        open(log, 'w').close()
    subprocess.run(['journalctl', '--rotate', '-q'], check=True)
    subprocess.run(['journalctl', '--vacuum-time=1s', '-q'], check=True)
    subprocess.run(['systemctl', 'start', 'guardkeep-helper.socket', 'guardkeep.service'], check=True)

    def is_healthy():
        login()
        now = call('/servers/local/state')['now']
        return now and all(w['up'] for w in now['websites']) and now['websites'] and all(s['state'] == 'running' for s in now['services']) and all(w['isKnown'] for w in now['watches'])
    until(is_healthy, 120, 'the server is healthy')
    # The timeline has to know how it was before.
    until(lambda: any(os.path.exists(f'{f}/timeline/timeline-files.json') for f in ('/var/lib/guardkeep-helper', '/var/lib/guardkeep')), 90, 'the timeline is there')


def result(id):
    incident = until(lambda: (lambda i: i if i['state'] not in ('queued', 'investigating') else None)(call(f'/servers/local/incidents/{id}')), 1500, 'the diagnosis')
    print(json.dumps(incident))


if __name__ == '__main__':
    what = sys.argv[1]
    if what == 'bridge':
        bridge()
    elif what == 'fresh':
        fresh()
    else:
        login()
        if what == 'ask':
            result(call('/servers/local/incidents', {'text': sys.argv[2]})['id'])
        else:
            result(until(lambda: next((i['id'] for i in call('/servers/local/state')['incidents'] if re.search(sys.argv[2], call(f"/servers/local/incidents/{i['id']}")['ruleKey'] or '')), None), 240, 'the problem is noticed'))
