# Stands in for an LLM, and for the receiver of a webhook. It does what the question says: "CHECK name {arguments}" first, then "RUN name {arguments}".
import http.server, json, re


class Handler(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers['Content-Length']))
        if self.path == '/hook':
            with open('/root/alerts', 'ab') as file:
                file.write(body + b'\n')
            self.send_response(204)
            self.end_headers()
            return
        prompt = json.loads(body)['messages'][1]['content']
        check = re.search(r'CHECK (\w+) (\{.*?\})', prompt)
        run = re.search(r'RUN (\w+) (\{.*\})', prompt)
        values = lambda text: [{'name': k, 'value': v} for k, v in json.loads(text).items()]
        answer = {'looking_for': 'x', 'step': 'diagnosis', 'check': 'none', 'check_arguments': [], 'summary': 'stand-in', 'cause': 'x', 'steps': [{'text': 'x', 'command': 'uptime'}], 'severity': 'low', 'actions': []}
        if check and '## Result of check' not in prompt:
            answer.update(step='check', check=check[1], check_arguments=values(check[2]))
        elif run:
            answer['actions'] = [{'action': run[1], 'reason': 'x', 'arguments': values(run[2])}]
        body = json.dumps({'choices': [{'message': {'content': json.dumps(answer)}}]}).encode()
        self.send_response(200)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *arguments):
        pass


http.server.ThreadingHTTPServer(('127.0.0.1', 9999), Handler).serve_forever()
