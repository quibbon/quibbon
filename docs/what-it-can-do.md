# What Quibbon can and can't do on your server

Quibbon can change your server only through actions that the settings file allows. The AI has no access of its own: it reads the results of
fixed checks and suggests actions from that list. A new installation starts in **dry run**, so it shows what an action would do and changes nothing.

This page describes version 0.55.0. [design.md](design.md) explains how it works inside.

## In short

| | By default | Can you change it? |
|---|---|---|
| Read the state of the server | yes | you choose the services, logs, websites and backups |
| Change something | no, dry run is on | yes, with `"dryRun": false` |
| Run an action without asking you | no | yes, for some actions, one by one, with the mode `auto` or "Runs by itself" under "Safety" |
| Block attackers without asking you | no | yes, a switch under "Safety" |
| Explain known attacks without the AI | yes | yes, a switch under "Safety" |
| Explain websites that are down without the AI when the cause is clear | yes | yes, a switch under "Safety" |
| Suggest any command, not only listed actions | no | yes, with `anyCommand`. You approve each one |
| Open a terminal in the browser | no | yes, on Linux, for people only |
| Be reached from other machines | no, the dashboard answers on the server itself | yes, with a phone, a hub, the viewer or your own proxy |
| Send log lines to an AI service | only if you choose one that runs elsewhere | use a local model, or none |

## What runs on the server

| Part | Account | What it does |
|---|---|---|
| `quibbon` | an account without rights | dashboard, alerts, the connection to the AI |
| `quibbon-helper` | root, or LocalSystem on Windows | reads what needs rights, and runs the allowed actions |

The helper cannot be reached over the network. It accepts only a closed list of requests from the first part, checks each one again, and keeps the audit log.

**So Quibbon does have full rights on your server.** The settings limit what it does with them. Whoever can edit those settings
can make it do anything, and only root or an administrator can.

## What it reads

- CPU, memory, disks, network, processes, services, containers and open ports
- the logs that you list, the output of the containers you watch, and the log of the system
- sign-ins, accounts, administrators, SSH keys and sudo rules
- names, sizes and dates in your backup folders
- which settings files changed, such as those in `/etc`. It keeps a fingerprint of each, not the text
- the settings that you list in `harness.appSettings`, and what the [kits](kits.md) that you use ask your databases and applications

For the hardening test, on Linux only:

- the settings of SSH, the rules of the firewall, and the permissions of important files in `/etc` and `/usr/local`
- from `/etc/shadow`, whether a password is empty or stored in an outdated way. The stored password itself goes nowhere

It never shows the environment of a container, which often holds passwords.

## What it can change

Each action has a mode: `ask` (the default), `auto` or `off`. The settings file sets it, and an administrator can choose another one under "Safety" on the dashboard, except
for what the file sets to `off`. You see exactly what will run before you approve it. If the server has
changed since then, so that the action would now do something else, it does not run.

| Action | Can it run without you? | Can you take it back? |
|---|---|---|
| Restart, start or reload a listed service or container | if you set `auto` | start or stop it again |
| Restart a unit that systemd reports as failed | if you set `auto` | no |
| Delete old files that match your folder, pattern and age | if you set `auto` | **no** |
| Change one listed setting to a permitted value | if you set `auto` | the old file is kept as a backup |
| Install waiting security updates (Debian, Ubuntu) | if you set `auto` | **no** |
| Renew a certificate, or run a listed backup | if you set `auto` | not needed |
| Block one address for some time | if you set `auto`, or with the switch for clear attackers | yes, and every block ends |
| Your own commands from the settings file | if you set `auto` | depends on the command |
| Actions of a kit | only those with a low risk, if you set `auto` | depends on the action |
| Block a range of addresses | never | yes, and every block ends |
| Stop a service | never | start it again |
| End a process | never | **no**, what it did not save is lost |
| Shorten the log of a container | never | **no** |
| Reboot the server, in the hours you allow | never | **no** |
| Update a container to a newer image | never | yes, for 14 days. Data that the new version converted may not fit the old one |
| Lock an account, switch off an SSH key, close a port, isolate a container | never | yes, "Undo" on the dashboard |
| Remember that a finding of the hardening test is intended. The server itself stays as it is | never | yes, "Undo" on the dashboard |
| End a login session | never | **no** |

At most `maxAutoPerHour` actions (3) run by themselves in an hour. The switch for clear attackers has a limit of its own: 60 addresses
in an hour, for 24 hours each.

What somebody adds on the dashboard to be watched never gets the mode `auto`.

## What the AI can do

It can ask for one of the read-only checks, suggest an allowed action, and explain what it found. It gets no shell, no file access and no password of the server.

- **It can be wrong.** Read a suggestion before you approve it, above all with a small local model.
- **It can be fooled.** Visitors can write text into your logs, and in our [tests](../README.md#which-local-model-is-good-enough) all three local models followed such a
  text. What they can suggest is still limited to the allowed actions, but those with the mode `auto` would run.
- **It is optional.** Without an AI, the monitoring, the alerts and the actions you start yourself still work.

## What leaves the server

Quibbon collects no usage data, and its author receives nothing. These connections go out:

| To | What | When |
|---|---|---|
| the AI you chose | results of checks, with log lines and addresses of visitors | during an investigation. With a local model, it stays on your machine |
| Telegram, your mail server, your webhooks | the alerts, with details of the problem | if you set them up |
| the maker of your phone's browser | encrypted alerts | if you add a phone |
| your hub | the state of the server and its incidents, and the questions for the AI of the hub | if you connect one |
| the websites you watch | a visit | regularly |
| the registries of your container images | a question about the newest version | if Docker containers are watched |
| Microsoft | a look at the list of .NET releases, without data about you | once a day |
| one.one.one.one and dns.google | a connection, to see whether the internet works | on a hub, or on a server that waits for its hub |

Known forms of passwords and keys are masked before text goes to the AI. This finds many secrets, but **not all of them**. Do not list a log that
contains secrets if your AI runs elsewhere.

Quibbon does not update itself. `sudo quibbon update` and the installation download it from GitHub.

## What it can't do

- Change something that no allowed action covers, unless you switch on `anyCommand`.
- Lock root or the last administrator, or switch off the last SSH key of an administrator.
- Close the ports of SSH, Quibbon or Tailscale.
- Block private addresses, the server itself, or an address in `harness.firewall.neverBlock`.
- Run a command that the AI wrote without an administrator who approves its full text. Phones can only decline one.
- Give the AI, a hub or a phone the terminal.

## What it does not protect you from

- **It is no replacement** for updates, backups, a firewall and good passwords. It sees a new account or an open port within minutes, but not everything
  that an attacker does.
- **Somebody who is already root** can change or stop Quibbon.
- **Somebody with the token, or with the account of an administrator,** can approve every action that is not `off`, and an administrator can let some run without asking. Keep it like a root password.
- **Somebody who takes over the part with the dashboard** can start the same actions, read what the checks show, and
  change what is watched. The helper refuses anything else.
- **Other people with an account on the server** can write to some logs, and so mislead Quibbon. Be careful with `auto` and with automatic blocking on a
  server that you share with people or applications you do not trust.
- **The first download from GitHub** is only compared with a checksum from the same place. That finds a broken download, not a release that somebody has
  tampered with. Later, `sudo quibbon update` takes only packages that are signed with the key of this project.

Nobody independent has reviewed Quibbon yet. Windows has had much less testing than Linux.

## A careful start

1. Install it on a server that is not your most important one, and leave dry run on for a week or two.
2. Read what it would have done. Then set `"dryRun": false` with `sudo quibbon edit`.
3. Set to `off` what you never want, for example `"modes": { "reboot_server": "off" }` in `harness`. The dashboard cannot switch that on again.
4. Leave the rest on `ask`. Use `auto` only for something harmless that you have approved several times.
5. Give people [accounts](../README.md#people-and-roles) with the smallest role that is enough, and keep the token for yourself.

To remove it, run `sudo quibbon uninstall`. That also removes its blocks in the firewall. With `--purge`, its settings and data go too.

If you find a way around any of this, please [report it in private](../SECURITY.md).
