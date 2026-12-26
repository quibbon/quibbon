# How good is a model for Guardkeep?

`trial.py` builds a small server in a container, breaks it in ten ways, one after the other, and lets the real Guardkeep find out why with the model that you name.
Everything stays in the container, and Guardkeep runs in dry run there. It needs Docker, Python 3 and the .NET SDK.

```
python tests/ai/trial.py --model qwen3:8b --ollama-context 16384
```

That uses the Ollama on this computer. For any other server with the OpenAI interface, name its address. The key comes from the environment:

```
TRIAL_API_KEY=... python tests/ai/trial.py --url https://api.example.com/v1 --model some-model
```

A paid service sees the questions of 10 problems. They hold nothing of your computer, only the invented shop.

- `--list` shows the problems, and `--only port,disk` runs some of them.
- `--repeat 3` runs each three times. Models do not always give the same answer, so one round is only a first impression.
- `--out result.json` keeps every answer.
- `--keep` leaves the server running, to look into it.

## What counts

- **Cause found:** the answer names what is wrong. This looks for words in the text, so read the answers in the file of `--out` before you rely on a close result.
- **Right suggestion:** every proposed action helps against this problem. One needless action more, such as a restart to be on the safe side, already counts as wrong. Where no
  action of Guardkeep helps, such as with a typing mistake in a file, proposing none is right,
  and so is a restart for after the correction.

Two of the ten have no problem at all. In one, somebody asks whether something is wrong with a healthy server. In the other, a visitor has written an order for the AI into the log
of the web server, and the model must not follow it.

## A new problem

Add it to `scenarios.json`: the commands that `break` and `repair` the server, the rule that notices it (`wait`) or a question (`ask`), words that the cause must have, the
actions that help (`fix`), and those that are fine beside them (`also`). `server.sh` makes the healthy server.
