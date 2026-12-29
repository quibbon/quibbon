# Opens a link for clients as a browser does, with a passkey made here: passkey.py HOST ADDRESS CODE. It prints the servers that it sees then.
import base64, hashlib, http.client, json, os, socket, ssl, sys
from cryptography.hazmat.primitives.asymmetric import ec

host, address, code = sys.argv[1:]
trust = ssl.create_default_context(cafile='/etc/quibbon/clients.crt')
connection = http.client.HTTPSConnection(host, context=trust)
connection.sock = trust.wrap_socket(socket.create_connection((address, 443), timeout=20), server_hostname=host)


def call(path, body=None, cookie=''):
    connection.request('GET' if body is None else 'POST', '/api' + path, None if body is None else json.dumps(body), {'Content-Type': 'application/json', 'Origin': 'https://' + host, 'Cookie': cookie})
    answer = connection.getresponse()
    text = answer.read().decode()
    if answer.status not in (200, 204):
        sys.exit(f'{path}: {answer.status} {text}')
    return json.loads(text) if text else None, answer.headers


encode = lambda data: base64.urlsafe_b64encode(data).decode().rstrip('=')
question = call('/client/invited', {'value': code})[0]
options = json.loads(question['options'])
point = ec.generate_private_key(ec.SECP256R1()).public_key().public_numbers()
key, number = os.urandom(16), lambda n: n.to_bytes(32, 'big')
cose = bytes.fromhex('a5010203262001215820') + number(point.x) + bytes.fromhex('225820') + number(point.y)
data = hashlib.sha256(host.encode()).digest() + bytes([0x45]) + bytes(4) + bytes(16) + bytes([0, len(key)]) + key + cose
attestation = b'\xa3\x63fmt\x64none\x67attStmt\xa0\x68authData\x58' + bytes([len(data)]) + data
client = json.dumps({'type': 'webauthn.create', 'challenge': options['challenge'], 'origin': 'https://' + host, 'crossOrigin': False}).encode()
credential = {'id': encode(key), 'rawId': encode(key), 'type': 'public-key', 'clientExtensionResults': {}, 'response': {'clientDataJSON': encode(client), 'attestationObject': encode(attestation), 'transports': ['internal']}}
cookie = call('/client/join', {'code': code, 'name': 'Laptop', 'ticket': question['ticket'], 'credential': json.dumps(credential)})[1]['Set-Cookie'].split(';')[0]
print(json.dumps(call('/servers', cookie=cookie)[0]))
