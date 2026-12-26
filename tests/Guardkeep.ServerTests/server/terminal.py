# Opens the terminal of the dashboard as its page does, types the lines given, and prints what came back. "wrong" uses another token.
import http.client, json, sys, threading, time

token = open('/var/lib/guardkeep/dashboard-token').read().strip()


def post(path, body, cookie=''):
    connection = http.client.HTTPConnection('127.0.0.1', 5088, timeout=60)
    connection.request('POST', '/api' + path, json.dumps(body), {'Content-Type': 'application/json', 'Cookie': cookie})
    return connection, connection.getresponse()


cookie = post('/login', {'token': token})[1].getheader('Set-Cookie').split(';')[0]
connection, answer = post('/terminal', {'token': 'wrong' if sys.argv[1] == 'wrong' else token, 'rows': 33, 'columns': 101}, cookie)
if answer.status != 200:
    print(answer.status, answer.read().decode())
    sys.exit()

seen = b''


def read():
    global seen
    while part := answer.read1(65536):
        seen += part


def wait(text):
    end = time.time() + 20
    while text.encode() not in seen and time.time() < end and reader.is_alive():
        time.sleep(0.05)


reader = threading.Thread(target=read, daemon=True)
reader.start()
for line in sys.argv[1:]:
    # "text>line" waits for the text before it types the line. "size" changes the size of the window.
    before, _, line = line.partition('>')
    wait(before)
    post('/terminal/' + answer.getheader('X-Terminal'), {'rows': 44, 'columns': 120} if line == 'size' else {'text': line + '\r'}, cookie)
if sys.argv[-1].endswith('exit'):
    reader.join(20)
else:
    time.sleep(1)
print(seen.decode(errors='replace'))
print('open' if reader.is_alive() else 'closed')
