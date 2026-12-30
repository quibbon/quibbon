# Opens a link for clients as a browser does, with a passkey made here: passkey.py HOST[:PORT] ADDRESS CODE. It prints the servers that it sees then.
# Later, with SERVER and "approve" or "decline" in place of the code, it decides on what waits in the first open problem of this server, and prints the answer.
import base64, hashlib, http.client, json, os, socket, ssl, sys
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec

name, address, *what = sys.argv[1:]
host, port = (name.split(':') + ['443'])[:2]
kept = '/root/passkey.json'
trust = ssl.create_default_context(cafile='/etc/quibbon/clients.crt')
connection = http.client.HTTPSConnection(host, int(port), context=trust)
connection.sock = trust.wrap_socket(socket.create_connection((address, int(port)), timeout=20), server_hostname=host)


def call(path, body=None, cookie=''):
    connection.request('GET' if body is None else 'POST', '/api' + path, None if body is None else json.dumps(body), {'Content-Type': 'application/json', 'Origin': 'https://' + name, 'Cookie': cookie})
    answer = connection.getresponse()
    text = answer.read().decode()
    if answer.status not in (200, 204):
        sys.exit(f'{path}: {answer.status} {text}')
    return json.loads(text) if text else None, answer.headers


encode = lambda data: base64.urlsafe_b64encode(data).decode().rstrip('=')
if len(what) == 2:
    server, kind = what
    known = json.load(open(kept))
    incidents = f'/servers/{server}/incidents'
    incident = next(i for i in call(f'/servers/{server}/state', cookie=known['cookie'])[0]['incidents'] if i['state'] == 'waitingForApproval')
    proposal = next(p for p in call(f"{incidents}/{incident['id']}", cookie=known['cookie'])[0]['proposals'] if p['state'] == 'pending')
    shown = {k: proposal[k] for k in ('preview', 'estimate', 'reason')}
    path = f"{incidents}/{incident['id']}/proposals/{proposal['id']}/"
    question = call(path + 'confirm', {'kind': kind, 'shown': shown}, known['cookie'])[0]
    client = json.dumps({'type': 'webauthn.get', 'challenge': json.loads(question['options'])['challenge'], 'origin': 'https://' + name, 'crossOrigin': False}).encode()
    data = hashlib.sha256(host.encode()).digest() + bytes([5]) + bytes(4)
    signature = serialization.load_pem_private_key(known['key'].encode(), None).sign(data + hashlib.sha256(client).digest(), ec.ECDSA(hashes.SHA256()))
    credential = {'id': known['id'], 'rawId': known['id'], 'type': 'public-key', 'clientExtensionResults': {}, 'response': {'clientDataJSON': encode(client), 'authenticatorData': encode(data), 'signature': encode(signature)}}
    print(json.dumps({'shown': proposal, 'answer': call(path + kind, {'ticket': question['ticket'], 'credential': json.dumps(credential), 'shown': shown}, known['cookie'])[0]}))
    sys.exit()

code = what[0]
question = call('/client/invited', {'value': code})[0]
options = json.loads(question['options'])
private = ec.generate_private_key(ec.SECP256R1())
point = private.public_key().public_numbers()
key, number = os.urandom(16), lambda n: n.to_bytes(32, 'big')
cose = bytes.fromhex('a5010203262001215820') + number(point.x) + bytes.fromhex('225820') + number(point.y)
data = hashlib.sha256(host.encode()).digest() + bytes([0x45]) + bytes(4) + bytes(16) + bytes([0, len(key)]) + key + cose
attestation = b'\xa3\x63fmt\x64none\x67attStmt\xa0\x68authData\x58' + bytes([len(data)]) + data
client = json.dumps({'type': 'webauthn.create', 'challenge': options['challenge'], 'origin': 'https://' + name, 'crossOrigin': False}).encode()
credential = {'id': encode(key), 'rawId': encode(key), 'type': 'public-key', 'clientExtensionResults': {}, 'response': {'clientDataJSON': encode(client), 'attestationObject': encode(attestation), 'transports': ['internal']}}
cookie = call('/client/join', {'code': code, 'name': 'Laptop', 'ticket': question['ticket'], 'credential': json.dumps(credential)})[1]['Set-Cookie'].split(';')[0]
with open(kept, 'w') as file:
    json.dump({'cookie': cookie, 'id': encode(key), 'key': private.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()).decode()}, file)
print(json.dumps(call('/servers', cookie=cookie)[0]))
