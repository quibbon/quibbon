# Security

Guardkeep can act on servers with full rights, so reports about holes are very welcome.

**Please report them in private**, not as an issue: [report a vulnerability](https://github.com/algiro/guardkeep/security/advisories/new). Say which version
you use, what an attacker needs, and what they get. An example that shows it helps most. You don't need to have a fix.

This is a project of one person, so an answer can take some days. Fixes come with a new version, and only the newest version gets them. You are named in the
notes of that version if you like.

[docs/design.md](docs/design.md) describes what each part may do, and what somebody could do who takes it over. A way around that is a hole, such as:

- an action that runs without an approval, or that does something else than what was shown to the person who approved it
- an LLM or a line in a log that leads to more than the actions in the settings
- a hub, server, PC or phone that can do more than it was allowed to
- the service without rights getting those of the helper

If a server of yours was attacked, please don't send logs with secrets or addresses of other people.
