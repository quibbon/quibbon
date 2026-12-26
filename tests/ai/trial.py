#!/usr/bin/env python3
"""Breaks a test server on purpose and measures how often a model finds the cause.

    python tests/ai/trial.py --model qwen3:8b --ollama-context 16384
    python tests/ai/trial.py --url https://api.example.com/v1 --model some-model --repeat 3

It needs Docker and the .NET SDK. The key of a paid model comes from the environment variable TRIAL_API_KEY. The test server is a privileged
container without a port to the outside; the questions of Guardkeep go through this program to the model. See README.md in this folder.
"""
import argparse, datetime, json, os, pathlib, re, subprocess, sys, threading, time, urllib.error, urllib.request

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent.parent
DATABASE = 'postgres:17-alpine'
sys.stdout.reconfigure(encoding='utf-8', errors='replace')


def run(*command, check=True, text=None):
    # As bytes, because Windows would change the ends of the lines.
    done = subprocess.run(command, input=text and text.encode(), capture_output=True)
    done.stdout, done.stderr = (part.decode(errors='replace') for part in (done.stdout, done.stderr))
    if check and done.returncode != 0:
        sys.exit(f'{" ".join(command[:6])} failed:\n{done.stdout[-1500:]}\n{done.stderr[-1500:]}')
    return done


class Model:
    """Answers what the bridge in the test server passes on."""

    def __init__(self, options):
        self.options, self.seconds, self.answers = options, 0.0, 0

    def ask(self, body):
        o = self.options
        body['model'] = o.model
        if o.ollama_context:
            # The OpenAI interface of Ollama cannot set the size of the context, and its default is too small for Guardkeep.
            schema = body.get('response_format', {}).get('json_schema', {}).get('schema')
            address = o.url.removesuffix('/').removesuffix('/v1') + '/api/chat'
            body = {'model': o.model, 'messages': body['messages'], 'stream': False, 'options': {'num_ctx': o.ollama_context, 'num_predict': 4096}, **({'format': schema} if schema else {}), **({} if o.think is None else {'think': o.think})}
        else:
            address = o.url.removesuffix('/') + '/chat/completions'
        headers = {'Content-Type': 'application/json'}
        if key := os.environ.get('TRIAL_API_KEY'):
            headers['Authorization'] = 'Bearer ' + key
        started = time.time()
        try:
            with urllib.request.urlopen(urllib.request.Request(address, json.dumps(body).encode(), headers), timeout=880) as response:
                answer, status = json.loads(response.read()), 200
        except urllib.error.HTTPError as e:
            return e.code, {'error': {'message': e.read().decode(errors='replace')[:500]}}
        except (OSError, ValueError) as e:
            return 502, {'error': {'message': str(e)}}
        self.seconds += time.time() - started
        self.answers += 1
        if o.ollama_context:
            answer = {'choices': [{'message': {'content': answer['message']['content']}, 'finish_reason': answer.get('done_reason', 'stop')}],
                      'usage': {'prompt_tokens': answer.get('prompt_eval_count', 0), 'completion_tokens': answer.get('eval_count', 0)}}
        return status, answer

    def serve(self, bridge):
        for line in bridge.stdout:
            question = json.loads(line)
            status, answer = self.ask(question['body'])
            try:
                bridge.stdin.write(json.dumps({'number': question['number'], 'status': status, 'body': answer}) + '\n')
                bridge.stdin.flush()
            except OSError:
                return


def grade(scenario, incident):
    diagnosis = incident.get('diagnosis') or {}
    said = ' '.join([diagnosis.get('summary', ''), diagnosis.get('cause', ''), *(f"{s['text']} {s['command']}" for s in diagnosis.get('steps', []))])
    actions = [f"{p['action']} {json.dumps(p['arguments'])}" for p in incident['proposals']]
    fits = [a for a in actions if any(re.search(f, a, re.I) for f in scenario['fix'])]
    rest = [a for a in actions if a not in fits and not any(re.search(f, a, re.I) for f in scenario.get('also', []))]
    return {
        'cause': bool(diagnosis) and all(re.search(c, said, re.I) for c in scenario['cause']),
        # Something else than what helps here is one more thing that a person must see through.
        'fix': bool(diagnosis) and not rest and (bool(fits) or not scenario['needsAction']),
        'actions': actions, 'said': said, 'checks': sum(e['kind'] == 'check' for e in incident['entries']),
        'refused': sum(e['kind'] == 'rejected' for e in incident['entries']), 'tokens': incident.get('tokens'),
        'note': '' if diagnosis else next((e['text'] for e in reversed(incident['entries']) if e['kind'] in ('note', 'rejected')), ''),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--url', default='http://127.0.0.1:11434/v1', help='of any OpenAI-compatible model server; the default is a local Ollama')
    parser.add_argument('--model', required=True)
    parser.add_argument('--context', type=int, default=0, help='what the model can hold, as llm.contextTokens')
    parser.add_argument('--ollama-context', type=int, default=0, help='the same, and have Ollama use it')
    parser.add_argument('--think', action=argparse.BooleanOptionalAction, help='with --ollama-context: whether a model that can think does so')
    parser.add_argument('--repeat', type=int, default=1)
    parser.add_argument('--only', default='', help='names of scenarios, with commas')
    parser.add_argument('--package', default='', help='an unpacked linux-x64 package; without it, one is built')
    parser.add_argument('--out', default='', help='a JSON file for all answers')
    parser.add_argument('--keep', action='store_true', help='leave the test server running, to look into it')
    parser.add_argument('--list', action='store_true')
    options = parser.parse_args()
    scenarios = [s for s in json.loads((HERE / 'scenarios.json').read_text(encoding='utf-8')) if not options.only or s['name'] in options.only.split(',')]
    if options.list:
        print('\n'.join(f"{s['name']:12} {s['title']}" for s in scenarios))
        return
    if not scenarios:
        sys.exit('There is no such scenario.')

    name = f'guardkeep-ai-{os.getpid()}'
    package = options.package
    if not package:
        print('Building the package', flush=True)
        run('dotnet', 'publish', str(ROOT / 'src/Guardkeep'), '-r', 'linux-x64', '-v', 'q', f'-p:PackageFolder={(HERE / "obj").as_posix()}/', '-p:PackageName=guardkeep')
        package = str(HERE / 'obj/guardkeep')
    print('Starting the test server', flush=True)
    run('docker', 'build', '-q', '-t', 'guardkeep-test-server', str(ROOT / 'tests/Guardkeep.ServerTests/server'))
    run('docker', 'run', '-d', '--name', name, '--privileged', '--cgroupns', 'private', '--tmpfs', '/run', '--tmpfs', '/tmp', '--tmpfs', '/var/lib/docker', '--tmpfs', '/var/lib/containerd', 'guardkeep-test-server')
    results = []
    try:
        shell = lambda command, check=True: run('docker', 'exec', name, 'sh', '-c', command, check=check)
        # A command that runs in the container while systemd starts keeps it from setting limits of memory later.
        time.sleep(8)
        run('docker', 'exec', name, 'timeout', '60', 'sh', '-c', 'until systemctl is-active -q docker; do sleep 1; done; systemctl is-system-running --wait >/dev/null; true')
        # Docker Hub only gives a number of images an hour, so the test server takes this one from here.
        if run('docker', 'image', 'inspect', DATABASE, check=False).returncode != 0:
            run('docker', 'pull', '-q', DATABASE)
        save_image = subprocess.Popen(['docker', 'save', DATABASE], stdout=subprocess.PIPE)
        subprocess.run(['docker', 'exec', '-i', name, 'docker', 'load', '-q'], stdin=save_image.stdout, stdout=subprocess.DEVNULL, check=True)
        shell('mkdir -p /root/guardkeep')
        run('docker', 'cp', package + '/.', name + ':/root/guardkeep/')
        for file in ('server.sh', 'inside.py'):
            text = (HERE / file).read_text(encoding='utf-8').replace('CONTEXT', str(options.ollama_context or options.context))
            run('docker', 'exec', '-i', name, 'sh', '-c', f'cat >/root/{file}', text=text.replace('\r', ''))
        shell('sh /root/server.sh')
        bridge = subprocess.Popen(['docker', 'exec', '-i', name, 'python3', '/root/inside.py', 'bridge'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding='utf-8')
        model = Model(options)
        threading.Thread(target=model.serve, args=(bridge,), daemon=True).start()

        for round in range(options.repeat):
            for s in scenarios:
                shell('python3 /root/inside.py fresh')
                shell(s['break'])
                started, seconds = time.time(), model.seconds
                done = run('docker', 'exec', name, 'python3', '/root/inside.py', *(('ask', s['ask']) if 'ask' in s else ('wait', s['wait'])), check=False)
                shell(s['repair'])
                if done.returncode != 0:
                    print(f"{s['name']:12} could not be tried: {done.stderr.strip()[-300:]}", flush=True)
                    results.append({'scenario': s['name'], 'round': round, 'isTried': False})
                    continue
                r = {'scenario': s['name'], 'round': round, 'isTried': True, 'seconds': round_(model.seconds - seconds), **grade(s, json.loads(done.stdout))}
                results.append(r)
                save(options, results)
                print(f"{s['name']:12} cause {'found ' if r['cause'] else 'MISSED'}  suggestion {'right' if r['fix'] else 'WRONG'}  {r['checks']} checks, {r['refused']} refused, {r['seconds']} s  {'; '.join(r['actions']) or r['note'][:150]}", flush=True)
    finally:
        if options.keep:
            print(f'The test server still runs. Remove it with: docker rm -f -v {name}')
        else:
            run('docker', 'rm', '-f', '-v', name, check=False)

    tried = [r for r in results if r['isTried']]
    save(options, results)
    if tried:
        tokens = sum((r['tokens'] or {}).get('input', 0) + (r['tokens'] or {}).get('output', 0) for r in tried) // len(tried)
        print(f"\n| Model | Cause found | Right suggestion | Time per problem | Tokens per problem |\n|---|---|---|---|---|\n"
              f"| {options.model} | {sum(r['cause'] for r in tried)} of {len(tried)} | {sum(r['fix'] for r in tried)} of {len(tried)} | {sum(r['seconds'] for r in tried) // len(tried)} s | {tokens:,} |")


def save(options, results):
    if options.out:
        pathlib.Path(options.out).write_text(json.dumps({'model': options.model, 'at': datetime.date.today().isoformat(), 'results': results}, indent=1, ensure_ascii=False), encoding='utf-8')


def round_(seconds):
    return int(seconds + 0.5)


if __name__ == '__main__':
    main()
