# Uses the dashboard as a person would. "state" and "timeline" show what it shows, "harden" runs the hardening test, "account" adds one, "invite" adds a client with a person and shows the code, "uninvite" removes both, "give" adds a server to the hub and gives it to a client, "take" removes it, "right" lets a person approve fixes, "say" writes into the open problem of a server, "undo" takes changes back, "updates" installs them as a hub does, "approve" is for one incident; anything else is asked, and what is proposed is approved.
import http.cookiejar, json, sys, time, urllib.error, urllib.request

opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


def call(path, body=None):
    request = urllib.request.Request('http://127.0.0.1:5088/api' + path, None if body is None else json.dumps(body).encode(), {'Content-Type': 'application/json'})
    text = opener.open(request, timeout=900).read()
    return json.loads(text) if text else None


call('/login', {'token': open('/var/lib/quibbon/dashboard-token').read().strip()})
server = '/servers/local'
if sys.argv[1] == 'state':
    print(json.dumps(call(server + '/state')))
elif sys.argv[1] == 'timeline':
    print(json.dumps(call(server + '/timeline')))
elif sys.argv[1] == 'harden':
    call(server + '/hardening/test', {})
elif sys.argv[1] == 'account':
    call('/accounts', {'name': sys.argv[2], 'role': 'operator'})
elif sys.argv[1] == 'invite':
    client = call('/clients', {'name': sys.argv[2]})
    print(call('/accounts', {'name': sys.argv[3], 'role': 'viewer', 'client': client['id']})['code'])
elif sys.argv[1] == 'uninvite':
    people = call('/accounts')
    for account in people['accounts']:
        if account['name'] == sys.argv[3]:
            call(f"/accounts/{account['id']}/remove", {})
    for client in people['clients']:
        if client['name'] == sys.argv[2]:
            call(f"/clients/{client['id']}/remove", {})
elif sys.argv[1] == 'give':
    call('/hub/servers', {'name': sys.argv[2], 'line': sys.argv[3]})
    call(f'/hub/servers/{sys.argv[2]}/client', {'client': next(c['id'] for c in call('/accounts')['clients'] if c['name'] == sys.argv[4])})
elif sys.argv[1] == 'take':
    call(f'/hub/servers/{sys.argv[2]}/remove', {})
elif sys.argv[1] == 'right':
    call('/accounts/' + next(a['id'] for a in call('/accounts')['accounts'] if a['name'] == sys.argv[2]) + '/approve', {'may': sys.argv[3] == 'yes'})
elif sys.argv[1] == 'problems':
    print(json.dumps(call(f'/servers/{sys.argv[2]}/state')['incidents']))
elif sys.argv[1] == 'say':
    incident = next(i for i in call(f'/servers/{sys.argv[2]}/state')['incidents'] if i['title'] == sys.argv[3])
    call(f"/servers/{sys.argv[2]}/incidents/{incident['id']}/messages", {'text': sys.argv[4]})
elif sys.argv[1] == 'undo':
    for change in call(server + '/state')['changes']:
        call(f"{server}/changes/{change['id']}/undo", {})
elif sys.argv[1] == 'updates':
    # Security updates on all servers of the hub, which is only this one.
    plan = call('/hub/updates/look', {})
    call('/hub/updates/start', {'plan': plan['plan'], 'servers': [s['name'] for s in plan['servers'] if not s['problem']]})
    while (step := call('/servers')['updates']['servers'][0])['step'] in ('waiting', 'installing'):
        time.sleep(1)
    print(json.dumps(step))
elif sys.argv[1] == 'approve':
    # What waits in the incident with this title.
    incident = next(i for i in call(server + '/state')['incidents'] if i['title'] == sys.argv[2])
    path = f"{server}/incidents/{incident['id']}"
    for proposal in call(path)['proposals']:
        call(f"{path}/proposals/{proposal['id']}/approve", {})
else:
    path = f"{server}/incidents/{call(server + '/incidents', {'text': sys.argv[1]})['id']}"
    incident = call(path)
    while incident['state'] in ('queued', 'investigating'):
        time.sleep(0.5)
        incident = call(path)
    for proposal in incident['proposals']:
        call(f"{path}/proposals/{proposal['id']}/approve", {})
    print(json.dumps(call(path)))
