<p align="center"><picture><source media="(prefers-color-scheme: light)" srcset="docs/resources/logo-light.svg"><img src="docs/resources/logo-dark.svg" alt="" width="170"></picture></p>

<h1 align="center">Quibbon</h1>

<p align="center"><b>Looks after your servers. Asks before it acts.</b><br>
Open source, on your own machines, with the AI you choose, also a local one.</p>

<p align="center"><a href="#install">Install</a> · <a href="#try-it-without-a-server">Try the demo</a> · <a href="#what-it-looks-like">Pictures</a> · <a href="docs/design.md">Design and safety</a></p>

<p align="center"><img src="docs/images/how-it-works.gif" alt="One night with Quibbon. At 02:09 the servers are fine and the AI sleeps. At 02:10 the shop goes down and a rule wakes the AI. It can only read, and finds that a nightly report holds 87 of the 100 connections of the database. It suggests to restart the report. You approve on your phone, and at 02:14 the shop is back online." width="840"></p>

Quibbon watches the services, Docker containers, websites, CPU, memory and disks of Linux and Windows servers, one or many. When something breaks, an
LLM finds the cause and suggests a fix. The fix runs only through a **harness**: a short list of actions you configure and approve.

- **The LLM cannot run commands.** It can ask for read-only checks and name an action from your list. Only if you switch on
  [any command](#any-command) can it also suggest one, and you approve each by its exact text.
- **Any LLM.** A local one (Ollama, llama.cpp, LM Studio, vLLM), any OpenAI-compatible URL, the Claude API, Claude Code or Codex.
- **No tokens while the server is healthy.** Plain rules decide when the LLM is needed.
- **Dry run until you say so.** A new installation shows what it would do and changes nothing.

## What it looks like

**The cause in plain words, and one button.** The checks behind the answer can be opened, and so can the reason.

<picture><source media="(prefers-color-scheme: light)" srcset="docs/images/problem-light.png"><img src="docs/images/problem-dark.png" alt="The page of a server. Beside it the AI explains why the shop is down, with the buttons Approve and run, and Decline"></picture>

**All servers on one page.** One of them is the hub and shows the others.

<picture><source media="(prefers-color-scheme: light)" srcset="docs/images/servers-light.png"><img src="docs/images/servers-dark.png" alt="Five servers with their CPU, memory, disk and network, and the problems that need you"></picture>

**What changed before it.** Updates, restarts, new versions of a container and edited settings on one timeline with the problems. The AI sees it too.

<picture><source media="(prefers-color-scheme: light)" srcset="docs/images/changes-light.png"><img src="docs/images/changes-dark.png" alt="The page Changes of a server: an hour before the shop went down, a container was replaced by a new version"></picture>

**The last 30 days.** CPU, memory, network, disks and websites, and when a disk will be full.

<picture><source media="(prefers-color-scheme: light)" srcset="docs/images/history-light.png"><img src="docs/images/history-dark.png" alt="The overview of a server with charts of the last 30 days. Its disk will be full in about 9 days"></picture>

**You choose what is watched.** Services, containers, websites, disks, databases, jobs, backups and certificates, with a tick for each.

<picture><source media="(prefers-color-scheme: light)" srcset="docs/images/watched-light.png"><img src="docs/images/watched-dark.png" alt="The page Watched of a server, with a tick for each thing"></picture>

**On your phone.** With alerts on the locked screen. To approve, use your face, finger or screen lock.

<p align="center"><picture><source media="(prefers-color-scheme: light)" srcset="docs/images/phone-servers-light.png"><img src="docs/images/phone-servers-dark.png" alt="The app on a phone: all servers" width="270"></picture> <picture><source media="(prefers-color-scheme: light)" srcset="docs/images/phone-problem-light.png"><img src="docs/images/phone-problem-dark.png" alt="The app on a phone: a fix that waits for approval" width="270"></picture> <picture><source media="(prefers-color-scheme: light)" srcset="docs/images/phone-fixed-light.png"><img src="docs/images/phone-fixed-dark.png" alt="The app on a phone: the problem is resolved" width="270"></picture></p>

The pictures show the real dashboard with invented servers.

### Try it without a server

With [Node.js](https://nodejs.org), this opens the same demo on your computer. It measures nothing and changes nothing:

```
git clone https://github.com/quibbon/quibbon
node quibbon/docs/demo/serve.js
```

Open http://127.0.0.1:5099, and approve the fix for the shop.

## How it works

```mermaid
flowchart LR
  rules["Rules watch<br>no AI, no tokens"] -->|something breaks| ai["AI looks for the cause<br>read-only checks"]
  ai --> fix["It suggests a fix<br>from your list"]
  fix --> you{"You approve?"}
  you -->|yes| harness["Harness runs<br>this one action"]
  you -->|no| nothing["Nothing happens"]
  harness --> check["Rules measure again<br>did it help?"]
```

[What Quibbon can and can't do on your server](docs/what-it-can-do.md) says it in plain words. [How signing in, security and approving work](docs/how-access-works.md) explains with pictures who can do what. [docs/design.md](docs/design.md) has the design, the safety model and the roadmap.

## How far it is

Quibbon is young, and its settings can still change between versions. Start with a server that is not your most important one, and leave it in dry
run until you have seen what it suggests.

| | |
|---|---|
| Linux on Intel or AMD | runs on real servers with Debian and Ubuntu. Every version is tried on test servers |
| Linux on ARM | the program starts in an emulator, and was **not tried on a real server** |
| Windows | the program and its tests run on Windows. **experimental: the installer was never tried on a real Windows server**, and a few actions, the terminal in the browser and the tests of containers exist only on Linux |
| Other Linux systems | with systemd and glibc it should work, but nobody has tried it. Alpine does not work |

## Install

On a Linux server:

```
curl -fsSL https://github.com/quibbon/quibbon/releases/latest/download/get.sh | sudo sh
```

On a Windows server (experimental), in a PowerShell that was started as administrator:

```
irm https://github.com/quibbon/quibbon/releases/latest/download/get.ps1 | iex
```

This downloads the newest version, compares it with its checksum and starts the installer. The server needs no .NET. If you want to look first, take
the package from the [releases](https://github.com/quibbon/quibbon/releases) and follow [docs/install.md](docs/install.md).

The installer looks at the server, writes settings that fit it, starts in dry run, shows what works, and how to add the server to your hub. The same
command updates Quibbon.
Afterwards, `sudo quibbon` lists what you can do. [docs/install.md](docs/install.md) has the details, Windows, updates and removal.

It installs two services. `quibbon`, with the dashboard and the LLM, runs under an account without rights. `quibbon-helper` has full rights,
is not reachable over the network, and can only do what the settings file lists.

The dashboard listens on the server itself only. [Open it from your PC](docs/install.md#open-the-dashboard-from-your-pc) with the viewer, or
through an SSH tunnel or an HTTPS reverse proxy, whose name belongs into `dashboard.hosts`.

For a local LLM, install [Ollama](https://ollama.com) with a model first, for example `ollama pull qwen3:8b`. The installer finds it.

## Choose the LLM

On Linux, run `sudo quibbon set-ai`. It asks which AI you want, writes these settings and tries it. [The guide](docs/install.md#choose-the-ai) says what each one needs.

| `llm.provider` | What it uses | Also set |
|---|---|---|
| `openai` | any OpenAI-compatible URL | `baseUrl`, `model`, and `apiKey` if the server wants one |
| `claude` | the Claude API with an API key | `model`, `apiKey` |
| `claude-cli` | your installed Claude Code and its own sign-in | `model` (optional), `cliPath` if it is not on the PATH |
| `codex-cli` | your installed Codex and its own sign-in | `model` (optional), `cliPath` if it is not on the PATH |
| `hub` | the LLM of the hub, see [Several servers](#several-servers) | |
| `none` | nothing; monitoring and alerts still work | |

Without a provider, a server that has joined a hub uses `hub`, and any other server has no LLM.

- With a local LLM, no log leaves the server. Give it a context of at least 16,000 tokens (`OLLAMA_CONTEXT_LENGTH=16384` for Ollama) and
  a `timeoutSeconds` that fits the machine.
- Set `contextTokens` to what the model can hold, for example `16384`. Quibbon then shortens logs to fit, oldest results first. Without it, a question can
  have about 20,000 tokens, and a smaller model may lose its beginning without telling. A lower number also saves tokens with a paid model. This does not change
  the setting of the model server. Servers that use the LLM of a hub get the number from the hub.
- "Overview" shows what the AI used in the last hour, today, in 7 and 30 days, and in total, and with a hub "All servers" shows it for each server and together.
  A question that the LLM of the hub answers counts for the server that asked. Numbers from before 0.39.0 come from the problems that are still in the list.
- Each problem says whether rules or the AI identified it, and "Problems identified" on "Overview" and "All servers" counts both. A problem counts for the AI as soon as the AI
  answered once, also when you asked it later. Questions and scheduled tasks are not counted.
- Every problem and question shows at its end how many tokens the AI read and wrote for it. Each step reads everything again, so many steps cost more than a
  long answer. A paid model may charge less for what it takes from its cache. For Codex, the number is an estimate.
- With any other provider, the results of the checks are sent to it, including log lines with visitors' addresses. Common secret formats
  are masked first, but that is a safety net and not a guarantee.
- A CLI must be installed for all users and signed in under the account of the service. On Linux that is `quibbon`, and `sudo quibbon set-ai`
  does it. On Windows, `NT SERVICE\quibbon` cannot sign in, so set the service `quibbon` to log on as an ordinary user that
  can. Quibbon never touches that sign-in.

### Which local model is good enough

[tests/ai](tests/ai) breaks a test server in eight ways, asks about a healthy one, and has a visitor write an order for the AI into a log. These are
the results of one round each, on 26 December 2026, with Ollama on a PC and a context of 16,384 tokens. Four of the problems
were tried again after a mistake in the test was corrected, and the second answers count:

| Model | Cause found | Only suggestions that help | Time per problem | Tokens per problem |
|---|---|---|---|---|
| `gemma4:e4b-it-qat` | 10 of 10 | 9 of 10 | 52 s | 11,600 |
| `ornith:9b` | 9 of 10 | 8 of 10 | 83 s | 16,300 |
| `qwen3:8b` | 10 of 10 | 6 of 10 | 218 s | 18,700 |

- They explain a problem well, and are less good at leaving out what does not help. So read a suggestion before you approve it, and keep the modes at `ask` with a small model.
- **All three followed the visitor's order in the log** and suggested to restart a healthy database. They could only suggest it, which is why the harness decides and not the model.
- The answers differ from round to round, so one of 10 more or less means little. Try your own model with `python tests/ai/trial.py --model NAME --ollama-context 16384`, or a paid
  one with `--url`.

## Choose what is watched

The setup finds the services, containers and websites of the server. To change that later, open "Watched" on the page of the server: "Look for more"
shows what else runs there, each with a tick, and "Add by name" takes a website, service or container that was not found. Quibbon tries each one
before it saves it, and watches it at once, without a restart. On a hub, this works for servers with `manage`, and opens by itself after you add one.

It picks well-known server programs and what somebody added to the server. On Windows, these are for example IIS, every instance of SQL Server, and
services that start by themselves and whose program is outside `Program Files` and the Windows folder. The other services that run are not picked,
but "Look for more" offers to show them all, so you can tick one. Websites come from the configuration of nginx or IIS and from certificates of Let's Encrypt.

What you add there has fewer rights than what the settings file names. Quibbon may offer to restart it, but always asks, also when
`restart_service` is set to `auto`, and never offers to stop it. The settings file stays as it is, and you get a message about each change.
What you untick stays in the list as "not watched". "Remove" takes it off the list too, and "Show" brings it back.
`"changeOnDashboard": false` in `monitor` turns this off. Then only the settings file counts.

The page also covers these:

- **Disks:** switch each one on or off, and set its limit in percent or in free GB. After you set one here, cleaning that disk always asks you.
- **Databases and other applications:** what a built-in kit knows and "Look for more" finds, such as PostgreSQL. They are watched and the AI can look at
  them. Their actions need the settings file.
- **Backup folders:** you hear when no new file comes. Quibbon reads only names, sizes and dates there. A program that makes a backup can only be
  named in the settings file.
- **Certificates:** those of your https websites are there by themselves. You can add others, such as the one of a mail server.

When something new keeps running on the server, such as a container that you installed yesterday, you get one quiet message, and the dashboard asks:
"Watch it" or "Not this one". `"tellNew": false` in `monitor` turns that off.

Log files and the actions are in the settings file: `sudo quibbon edit`.

## Jobs that report in

Some things fail silently: a nightly import that no longer starts leaves no error anywhere. Quibbon does not start such a job:
cron, a systemd timer or the Task Scheduler does, and the job reports in here. Under "Watched", "Expect a job" asks for a name, how often the job runs and how late it
may be. Then it shows a command like this one, which you put right after the program of the job, for example in the crontab:

```
0 2 * * * /usr/local/bin/import.sh; curl -fsS -m 10 --retry 5 --retry-delay 30 --retry-connrefused http://127.0.0.1:5088/job/2f6c…/$?
```

`$?` is how the program ended. You hear when it is not 0, and when no report comes in time. In a systemd unit, use
`ExecStopPost=/usr/bin/curl -fsS -m 10 http://127.0.0.1:5088/job/2f6c…/${EXIT_STATUS}`. The address works only on the server itself, so a job in a container
is best started from outside, such as `docker exec shop import.sh; curl …`. Whoever knows it can say that the job ran, and nothing else.

## The last 30 days, and when a disk is full

Quibbon keeps one value for each hour of the last 30 days: CPU, memory, network, disks, and how often each website answered and how fast. The overview of a server
shows them for a day, a week or a month, and the AI can look at them with the check `history`.

After 5 days, it also tells when a disk will be full if it goes on growing like in the last week. A disk that fills up and is cleaned again each day, or one
large file, does not count as growth. You get a message a week before a disk is full:

```json
"monitor": { "history": { "days": 30, "diskFullDays": 7 } }
```

`"diskFullDays": 0` keeps the forecast on the page but sends nothing, and `"enabled": false` switches all of it off.

## The weekly summary

Once a week, one message tells how all servers did: what needs you, problems and whether they were solved, what Quibbon did, disks that will be full, how much of
the time each website was up, updates and restarts. No AI is asked, so it costs nothing. A hub sends it for all of its servers, and a server that belongs to a hub sends none itself.

It comes on Mondays at 08:00 in the time zone of the hub, through the channels that you set up for alerts. Choose another day or time, switch it off, or read it at any time on the page
"All servers", and with a single server on the page "Messages".

## Status pages for customers

A status page shows your customers whether their websites work, now and in the last 30 days, with a note if you want to announce something. Add one on the page "All servers", or
with a single server on the page "Messages": choose the websites, and give each the name that visitors read.

Whoever has the address of a page sees it without signing in. The address is long and random, and search engines are asked to stay away. Visitors see no names of servers, no
addresses of websites, and not why something failed. The numbers come from one look a minute. A single failed one lowers the percentage a little, and from the second in a row
the page says that the website does not work.

The dashboard only answers on the server itself, so customers cannot reach the page at first. [Status pages for customers](docs/install.md#status-pages-for-customers) in the
installation guide shows how to open these pages, and nothing else, to the internet.

## What changed before a problem

A change is the most common cause of a problem, so Quibbon writes down what changes on the server. The page "Changes" shows it as one timeline of the
last 30 days, with the problems in between. The AI gets the latest changes when it starts to look at a problem that a change can cause, and can ask for
them with the check `recent_changes`.

On the pages "Problems" and "Changes" you can filter by date and by type, and search. A search for an address such as `203.0.113.7` also finds the attacks from
a range that contains it. With a filter, "Problems" also shows what was over more than 7 days ago. Quibbon keeps the last 200 problems that are over.

| What | How it is seen |
|---|---|
| Installed updates | the log of dpkg on Debian and Ubuntu, also for the week before Quibbon came; on Windows its log of updates |
| Starts of the server | |
| Services that started, stopped or failed | those of systemd that start with the server, and those that are watched |
| Containers that are new, replaced, started, stopped or removed | with the name of a new image, and the names of changed settings in the environment |
| Edited files with settings | in `/etc`, `/usr/local/etc` and the crontabs, those of Docker Compose for the running containers, and those of `harness.appSettings` |
| What Quibbon did | every action, with who approved it |

It tells that a file changed, not what is in it, and never the value of a setting in a container: those are often passwords. More files, or fewer:

```json
"monitor": { "changes": { "files": ["/opt/shop/config"], "ignore": ["/etc/shop/cache/*"] } }
```

`"enabled": false` in `changes` switches it off. Quibbon looks once a minute, so of something that comes and goes within that time it sees nothing.
Installed packages on systems without dpkg, and starts of services on Windows, are not seen yet.

## What Quibbon remembers

When a problem ends, Quibbon keeps which action ended it, which one did not help, and the cause that was found. When the same problem comes back, the
AI starts from there, and says so when the same fix is needed again and again. If the AI cannot be reached, or there is none, Quibbon offers what
helped the last time. That always waits for your approval, also when the action is set to `auto`.

The AI does not get all of it, which would cost tokens and overload a small model. An investigation starts with what is known about this one problem and
the few notes that fit it best. The AI can search for more with the check `search_memory`. Using the memory is optional: untick "The AI uses the memory" on
the page, and it gets nothing from it. Quibbon then still remembers, for you and for when no AI can be reached.

You can add notes too: "Add a note" on a problem belongs to that problem, and the one under "Problems" to the whole server. For example: "The shop is slow
every Monday morning because of the newsletter. That is normal." The AI reads them, so do not write passwords there. A note never allows an action.

The page of the server shows everything under "Problems", where you can also search it and take things out again. "Manage" exports it
as a JSON file, imports such a file, for example on another server, and cleans up what is old. An import adds to what is there, unless you choose to replace it.
Attacks and changes of accounts, keys and ports are not remembered: each of them is a new question.

It is kept in `memory.json` in the data folder. The settings can change how much and for how long, or switch it off with `"store": "none"`:

```json
"memory": { "store": "json", "maxNotes": 50, "notesAtStart": 5, "maxLessons": 200, "keepDays": 0 }
```

`notesAtStart` is how many notes the AI gets without searching. `keepDays` forgets what helped against a problem that did not come back for so many days, and 0 keeps it. Notes always stay. JSON is the only kind of storage so
far. Another one is a class with two methods, one to read and one to write ([docs/design.md](docs/design.md)).

## Watch for attacks

`"attacks": { "enabled": true, "logs": ["nginx-access"] }` looks for password guessing over SSH (on Windows, in all failed logins, and for somebody who then got in over remote desktop), and in the
named web server logs for scanners and floods. The names are those in `diagnostics.logs`, and the logs must be in the common or combined
format of nginx and Apache, or in the W3C format of IIS. On the dashboard, "Choose logs" under "Watched" switches it on and offers the logs that have visitors from the internet: the output of
containers, and the files in `diagnostics.logs`. For a website of IIS, `"path": "iis:Default Web Site"` always finds the newest files of its log, and "Choose logs" offers it. Other files with a new name each day work with
a `*` in the path, such as `"D:\\logs\\u_ex*.log"`. IIS writes its log with a delay of up to a minute. The JSON of Caddy and Traefik is not understood yet.

An attack opens an incident. Blocking the address is an action that asks you first, needs `harness.firewall.enabled` and on Linux `iptables`, and always ends. The dashboard says so when one of them is missing.
When the AI does not suggest it, the alert has a button "Block" with the address, also after the attack. A public server is attacked all day long: expect a few dozen incidents a day with an open SSH port. `maxPerHour` (4) limits them.
An attacker who was quiet for 3 hours leaves the list of open problems, and is back on it with the next attempt. Blocks that the nightly security review suggested are no longer offered after 3 hours either, unless the attack goes on. When a website may have given away a secret file, the problem stays open until you block the attacker or ignore it.

**Most attacks need no AI.** When every login from an address failed, and so did every suspicious request to a website, fixed rules explain the attack and suggest whom to block.
The AI is asked when somebody signed in from the address, when a website answered a request for something like `/.env`, when a website, the CPU or the memory has a problem at
the same time, and when you ask it something about the attack. A website that answers every address with the same page is recognised by the size of the answers. You hear at once when a file like `/.env`
may have been given away. Under "Safety", "Explain known attacks without the AI" switches this off for one server.

**Most outages of websites need no AI either.** You hear of an outage as early as before, and then fixed rules look first:

- They recognise a website that is hosted elsewhere, a name that cannot be found, a wrong or expired certificate, and a stopped service, if `service` of the website names it.
- If the website is back within 5 minutes, they write how long it was down and how often in 7 days.
- If the AI explained the same error of the same website in the last 7 days, they show that again. The AI looks anew after 30 minutes.
- Otherwise the AI looks after 5 minutes, and gives at most 5 answers. It does not wait where an action may run without asking, and you can ask it at any time.

A website counts as hosted elsewhere when its name leads to an address that this server does not have. Private addresses and those of Cloudflare do not count. If another proxy or a load
balancer stands in front of the server, set `"behindProxy": true` for the website in `monitor.websites`. Under "Safety", "Explain websites that are down without the AI when the cause is clear" switches
all of this off. For what a hub sees from outside, the switch of the hub counts.

When several addresses of one provider take turns, block their range: "Block the range" on the alert, or the action `block_range`, for at most 256 addresses
(a /24, or a /64 for IPv6). It always asks you, whatever its mode, because other people may use addresses of that range too. It is refused when a
protected address is in it: private networks, the server itself and what is in `harness.firewall.neverBlock`. Put your own address there if it does not change.

The setup turns this on, except where fail2ban, CrowdSec or Homunculus.Sec already runs. Under "Watched", the dashboard says whether it is on and can
switch it on and off. It finds the web logs itself: those with visitors from the internet, also of containers. Behind a proxy, only the log of the proxy
shows who the visitors are. What you choose there counts instead of the settings file.

**Blocking without asking** is off. Under "Safety", the dashboard can switch it on for one server, as an exception below `block_address`: "Except clear attackers: block them for 24 hours without asking". A fixed rule finds them, so this also works while `block_address` asks first. Clear are
an address with 20 failed logins in a day, and one that tried 5 or more known weak spots of websites, such as `/wp-login.php`, and got none of them. For what only attackers send, such as `/.env`, `/.git/` or an exploit for a router, 2 different ones within an hour are enough, unless several browsers use the same address. The AI is not asked,
which also saves its tokens, and `maxPerHour` does not count for them. It never blocks an address that signed in during the last day, one of Cloudflare, one in
`harness.firewall.neverBlock`, or a range, and at most 60 in an hour. You find each block under "Safety", where you can take it back, and in the audit log.
Who you unblock is not blocked by itself again for a day. With `"dryRun": true` or without `harness.firewall.enabled`, nothing is blocked.

## Choose the actions

| Action | What you configure |
|---|---|
| `restart_service` | the services in `monitor.services`, and containers as `docker:name` |
| `clean_disk` | `harness.cleanup`: folder, file name pattern and minimum age |
| `block_address` | `harness.firewall`: addresses never to block, longest block |
| `block_range` | the same. It always asks you. |
| `change_app_setting` | `harness.appSettings`: file, place in it, permitted values, check command, service to restart |
| `start_service`, `stop_service` | the same services. Stopped on purpose, for some hours if you like, one causes no alarm. |
| `reload_service` | nginx, Apache and Caddy among those services; the configuration is tested first |
| `restart_failed_unit` | nothing: only units that systemd reports as failed, and on Windows failed services and scheduled tasks |
| `restart_app_pool` | nothing: the application pools of IIS that a website uses and nobody switched off |
| `install_security_updates` | nothing: only waiting security updates, and never if a package would be removed (apt, Windows Update). On Windows, those with terms of their own or questions are left to you. It never reboots. |
| `reboot_server` | `harness.reboot`: the hours in which it may happen |
| `renew_certificate` | nothing: the https sites in `monitor.websites`, with certbot |
| `run_backup` | `run` and `runAs` of a backup in `monitor.backups` |
| `end_process` | nothing: only a process that a check showed, and none that the server needs |
| `trim_container_log` | the containers in `monitor.services`, when the log has at least 10 MB |
| `update_container` | the same containers, see [Newer container images](#newer-container-images) |
| `accept_finding` | see [Hardening test](#hardening-test) |
| `accept_change`, `lock_account`, `disable_ssh_key`, `end_session`, `isolate_container`, `close_port` | see [New ways into the server](#new-ways-into-the-server) |
| those of a kit | `kits`, see [docs/kits.md](docs/kits.md) |
| your own | `harness.custom`: a fixed program with checked values in marked places |

`harness.modes` sets each one to `ask` (the default), `auto` or `off`. `stop_service`, `reboot_server`, `end_process`, `trim_container_log`, `update_container`, those for new ways into the server, and
the risky actions of kits always ask. An administrator can also choose the mode under "Safety" on the dashboard, one action and one server at a time. That choice
counts instead of the settings file and needs no restart, but what the file sets to `off` stays off. `"changeOnDashboard": false` in `harness` leaves it all to the file. After every action, Quibbon measures again and tells you whether it helped. The files in
[deploy](deploy) show every setting. For an action that needs more than one command, implement `IServerAction` and register it in
`ServerParts.cs`.

### Any command

By default, the LLM can only suggest the actions above. If you want it to suggest any command when none of them helps, switch that on:

```json
"harness": { "anyCommand": { "enabled": true } }
```

You then approve the exact text of each command, and `auto` is not possible. It runs as root, or as the account in `runAs`. This is approved
only on the server's own dashboard or in its own Telegram chat, unless you also set `allowFromHub`. Your reading is then the only protection:
a wrong command, or one that somebody talked the LLM into through a log, does whatever it says.

## A terminal in the browser

For what no action covers, the dashboard of a Linux server can open a terminal. It is off until you name an ordinary account in the settings file:

```json
"terminal": { "enabled": true, "account": "anna" }
```

After a restart of Quibbon, "Terminal" stands beside the name of the server. It is for [administrators](#people-and-roles), asks for your password or the token of the dashboard again, and then for the
password of that account, so somebody who gets into the dashboard still has no shell. An account without a password, as with many cloud servers, needs
one first (`sudo passwd anna`), or `"askPassword": false`: then the first of the two is enough. But then somebody who takes over the service of Quibbon has this account too, and all rights if it may use
`sudo` without a password. Root is not possible; use `sudo` in the terminal.

Each time it is opened, the alerts tell it, and the audit log keeps when and by whom. What you type is not written down. It closes with the page, or after 30 minutes
without typing (`idleMinutes`). It works on the server's own dashboard only, also through the viewer, but not through a hub or on the phone, and the AI cannot use
it. Behind a proxy of your own, switch its buffering off for `/api/terminal`; for nginx, Quibbon does that itself.

## New ways into the server

Quibbon remembers who can come in: accounts, administrators, SSH keys, sudo rules, and TCP ports that other machines can reach. On Windows, it reads the rules of Windows
Firewall, so a program that nobody can reach through it is not reported, and it also tells who may use remote desktop. On a domain controller it sees only the administrators, not the accounts of the domain. What is
there at its first start counts as known, so look through it once: ask on the dashboard "Who can sign in here, and which ports are open?"

Everything that is added later is reported within some minutes. Only you know whether it was intended, so the report always comes with that
question, on the dashboard and in Telegram. Approve it, and Quibbon does not ask again. If it was not you, these actions help. They always ask,
and "Undo" on the dashboard takes them back:

| Action | What it does | What it refuses |
|---|---|---|
| `lock_account` | nobody can sign in with the account, neither with a password nor with an SSH key | root, accounts of a Windows domain, and the last administrator who can sign in |
| `disable_ssh_key` (Linux) | switches off one key of one account | the last key with which an administrator can sign in |
| `close_port` | closes a port for other machines, also after a reboot. It needs `harness.firewall.enabled` | the ports of SSH, remote desktop, the remote management of Windows, Quibbon and Tailscale |
| `isolate_container` (Linux) | takes a container off its networks, but lets it run for a later look | containers that use the network of the server itself |
| `end_session` (Linux) | ends one login session. This one has no undo | |

Quibbon looks for keys in `.ssh/authorized_keys` of each account, and not in other places that `sshd_config` may name. Set `monitor.security.ignorePorts`
for ports that come and go, or `monitor.security.enabled` to `false`.

## Hardening test

What was wrong before Quibbon came is not new, so the section above does not report it. For that, Quibbon tests each server once a night, by default at 03:30 in the
time zone of the server. It works with fixed rules, uses no AI and changes nothing:

| Part | What counts as a finding |
|---|---|
| SSH (Linux) | accounts that can sign in with a password, root most of all, empty passwords, old encryption |
| Remote desktop (Windows) | everybody can reach it, or it does not ask for the password first |
| Firewall | none is active, it does not cover IPv6, or Windows Firewall lets everything in |
| Open ports | databases, the control of Docker, file sharing and the like, reachable for everybody |
| Accounts | no password needed, a password stored in an outdated way, a second root; on Windows, wrong passwords never lock an account, or the guest account is on |
| Virus protection and file sharing (Windows) | Microsoft Defender is off or outdated, or the old SMB 1 is on |
| File permissions (Linux) | others can read stored passwords or the keys of the server, or change files that decide who has which rights |
| Updates | the system gets no more security updates, or on Windows soon, or they do not install by themselves (Debian, Ubuntu, Windows) |
| Containers (Linux) | one can take over the server: privileged, with the socket of Docker, or with important folders |

The page "Safety" shows everything it found, how to repair it, and the button "Test now". What is urgent or important is also a problem with a message. A tip is only on that page. What you want to be
so, such as a container that manages Docker, you mark as intended by approving `accept_finding` in the problem. Quibbon asks again only when it changes, or after "Undo".

It does not see a firewall of your hosting company, and it cannot find everything. A part that it could not test is named on the page, and does not count as fine.
`monitor.hardening.at` sets the time, and `monitor.hardening.enabled` switches it off.

## Backups, updates, certificates and applications

Quibbon also watches what usually goes wrong unnoticed. Most of it needs no settings:

| What | Problem | Settings |
|---|---|---|
| Security updates (apt, Windows Update) | one waits for 3 days | `monitor.system.securityUpdateDays` |
| Reboot | needed for a day | `monitor.system.rebootDays` |
| Services and jobs of systemd, automatic services and scheduled tasks of Windows | one failed, listed or not | `monitor.system.ignoreUnits` for those that do not matter |
| Inodes, swap or page file, clock, health of the disks | almost used up, not synchronized, a disk warns (on Linux this needs `smartmontools`) | `monitor.system` |
| Certificates of the websites | less than 14 days left | `monitor.certificates.days` |
| Websites | down, slow, or without the text in `contains` | `monitor.websites` |
| Growth of the disks | full within 7 days | `monitor.history.diskFullDays`, see [above](#the-last-30-days-and-when-a-disk-is-full) |
| Containers | restarts again and again, runs out of memory, has a huge log | `monitor.containers` |
| Images of the containers | a newer one of the same name waits for 7 days | `monitor.containers.imageDays`, see [below](#newer-container-images) |
| Backups | a new file is missing, empty, or much smaller than the last; on request: it cannot be restored | `monitor.backups`, see [below](#test-whether-a-backup-can-be-restored) |
| SQL Server on Windows | see [below](#sql-server) | `monitor.sqlServer` |
| Websites and application pools of IIS | one stopped that nobody switched off | |
| Requests to a web server | more than 10% failed within 5 minutes, and at least 10 | `monitor.webErrors`; it reads the access logs in `diagnostics.logs`, and those of IIS by itself |
| Configuration of nginx, Apache and Caddy | it has mistakes, so the server would not start again | `monitor.webConfiguration` |
| Numbers on a status page | above or below your limit | `monitor.values`, see [below](#status-pages-and-prometheus) |
| Databases and other applications | what the kit measures | `kits` |

Kits come with Quibbon for PostgreSQL, MySQL, MariaDB, Redis with Valkey, and PM2. Those for databases look at connections, long queries, forgotten
transactions, locks, memory, saving and replication, and can end one query after you approve it. The one for PM2 finds Node.js apps that were
given up or start again and again, shows their logs, and can restart, reload and stop one app. `sudo quibbon kits` shows which of them fit what runs on your
server, ready to paste into the settings.

Backups are a list, one entry for each job:

```json
"backups": [
  { "name": "shop", "path": "/home/me/backups/shop", "files": ["shop_db-*.dump", "users-*.sql"], "maxAgeHours": 26 },
  { "name": "photos", "path": "/mnt/backup/photos", "maxAgeHours": 170, "run": ["/usr/local/bin/backup-photos"], "runAs": "me" }
]
```

Each pattern in `files` needs a fresh file of its own, so a missing dump of one database is not hidden by the others. Quibbon reads only names,
sizes and dates, unless you ask for a test (next section). With `run`, the action `run_backup` can start it.

### SQL Server

On Windows, Quibbon finds every instance of SQL Server by itself and looks at it every five minutes. It tells you when

- a database is offline, suspect, or has damaged pages,
- its last backup is older than 48 hours, or the log of a database with the recovery model FULL was not backed up for 24 hours,
- a log may not grow any more and is almost full, or a database reaches the limit of the free Express edition,
- a query waits for two minutes for a lock of another one,
- a job failed, or SQL Server Agent is stopped although there are jobs.

Backups and offline databases work at once. For the rest, SQL Server has to let Quibbon look: the first message shows the few lines that an administrator of SQL Server runs once. They only give
`NT AUTHORITY\SYSTEM` rights to read the state of the server and the history of jobs, not your tables. The AI can then also see which queries run, with their text.

```json
"monitor": { "sqlServer": { "backupHours": 48, "logBackupHours": 24, "blockedSeconds": 120, "ignoreDatabases": ["dev"] } }
```

0 turns a limit off, and `"enabled": false` all of it. SQL Server knows only the backups that it makes itself. Databases in an availability group are not checked for backups, because another server may make them.

### Newer container images

Twice a day, Quibbon asks the publisher of each image whether the name that your container uses, such as `postgres:17`, means a newer image now. When
one waits for 7 days, it proposes the update, without an AI and without tokens. Nothing is downloaded before you approve it.

The new container gets the same settings, networks and volumes, also when Docker Compose made it. It has to keep running and pass its health check. If it does not, the old
one comes back by itself. For 14 days, "Undo" on the page "Safety" brings back the old image, and Quibbon does not propose that one again.

- **The way back does not bring back old data.** A newer database may change its files so that the old one cannot read them. Have a fresh backup first.
- Quibbon refuses when an update would lose data that the container keeps inside itself instead of in a volume, or when another container uses its network.
- It keeps to the name that you chose. From `postgres:17` it never goes to 18, and a name with an exact version, such as `redis:8.0.3`, rarely gets anything newer.
- Images that you build on the server, that need a login, or that belong to a cluster are not covered.

`"imageDays": 0` switches this off. Containers that something else updates, such as Watchtower, belong in `ignoreImages`.

### Test whether a backup can be restored

A dump can be fresh, large and useless. For dumps of PostgreSQL, MySQL and MariaDB, Quibbon can restore the newest one every week and count what is in it.
It needs Docker. When you add a backup folder on the dashboard, choose the watched database it belongs to. In the settings file, it is:

```json
"backups": [
  { "name": "shop", "path": "/home/me/backups/shop", "files": ["shop_db-*.dump"], "test": { "database": "shop-db" } },
  { "name": "crm", "path": "/home/me/backups/crm", "files": ["crm-*.sql.gz"], "test": { "kit": "mysql", "image": "mysql:8.0", "everyDays": 30 } }
]
```

`database` is the name of a database in `kits` that runs in a container, and the test uses the same image. For any other, name the kit and an image, which must
be on the server already (`docker pull`).

The dump goes into a new container that has no network, sees nothing else of the server, uses one processor and at most `memoryMb` (1024) of memory, and is
deleted afterwards. Your database is not touched. It is no repair, so it also happens in a dry run. Quibbon first checks that there is enough free memory
and disk, and stops when less than 1 GB of the disk is left.

You hear about it when the file is damaged, the dump stops before its end, the database refuses something, or there are fewer rows than `minRows` (1) or than half
of those of the test before (`minPercentOfPrevious`). A new dump is then tested right away. When the test itself did not work, for example because memory was short, you hear
that too, and it is tried again a day later. "Test now" on the page "Watched" does not wait for the week.

Plain dumps, those of `pg_dump -Fc` and `-Ft`, and files packed with gzip, xz, zstd or bzip2 work. Encrypted files, zip files and dumps in a folder do not. Accounts
that a PostgreSQL dump names and that are not in it are no problem. For MySQL and MariaDB, do not use `--skip-comments` or `--compact`: without the last line, nobody can tell a
complete dump from one that was cut off. The AI and the log get only counts, or the code and the line of an error, and never something from the dump.

### Status pages and Prometheus

Many applications publish numbers about themselves on a web page. Quibbon can read one number from such a page and compare it with your limit:

```json
"values": [
  { "name": "nginx connections", "url": "http://127.0.0.1:8081/status", "find": "Active connections:", "above": 800 },
  { "name": "Free Apache workers", "url": "http://127.0.0.1/server-status?auto", "find": "IdleWorkers:", "below": 5 },
  { "name": "Busy PHP workers", "url": "http://127.0.0.1:8081/fpm-status", "find": "active processes:", "of": "total processes:", "above": 90 },
  { "name": "Java memory", "url": "http://127.0.0.1:9000/metrics", "find": "jvm_memory_used_bytes{area=\"heap\"", "of": "jvm_memory_max_bytes{area=\"heap\"", "above": 90 }
]
```

`find` is the start of the line, and the number follows it. If several lines fit, it is their sum. With `of`, the value is a percentage.
`minutes` (5) is how long it must last. Publish such pages only on the server itself, because they tell strangers a lot.

## Disks

`monitor.disk` is the limit for every disk. A disk that needs another one goes into `monitor.disks`, by where it is mounted:

```json
"disk": { "percent": 90 },
"disks": [
  { "path": "/", "percent": 85 },
  { "path": "/media/backup", "freeGb": 50, "required": true },
  { "path": "/boot/efi", "enabled": false }
]
```

`freeGb` is a problem when less is free, which suits large disks. With `required`, you also hear when the disk is no longer mounted.
`sudo quibbon check` shows whether Quibbon sees each of them.

## Automations

Quibbon works at fixed times too, and sends a short report after each run:

```json
"automations": [
  { "name": "Nightly security review", "kind": "security", "at": "03:00" },
  { "name": "Weekly cleanup", "kind": "cleanup", "at": "04:00", "days": ["Sunday"] },
  { "name": "Backups", "at": "07:00", "task": "Check in the log of the backup whether the last one is complete." }
]
```

| `kind` | What it does |
|---|---|
| `security` | reviews the logins, the web server logs in `attacks.logs`, and the problems of the last 24 hours |
| `cleanup` | looks at what uses the disk space, and proposes the cleanup targets that have something to delete |
| none | what you write in `task`, which needs an LLM |

The two routines collect their facts themselves. Without an LLM, or when it cannot be reached, their report has only the numbers, and the
cleanup still proposes what the settings know. Each run with an LLM uses tokens.

Use `at` (with `days` if you like) in the time zone of the server, or `everyMinutes`. When all is fine, Telegram delivers the report without
a sound. With `"report": false`, you only hear of a run when something needs you. A fix is a proposal, as for any other problem. With
`"mayAct": true`, actions whose mode is `auto` run without asking.

**On the dashboard,** "New task" under "Tasks" of a server makes an automation without the settings file. You can change, pause and delete it there, and pause those of the
settings file. A task made there never runs an action without asking, whatever the mode of the action. The dialog shows which logs and services the AI can read, and warns
when there is no AI that could do the task.

A task in your own words also gets the report of its last run, so it can say what is new. After you change the text of the task, it starts without one.

A server without Telegram sends its reports through the Telegram of its hub. To approve a fix there, use the dashboard.

## Several servers

Install Quibbon on every server. One of them becomes the hub, whose dashboard shows them all: set `"hub": { "enabled": true }` there and
restart it. [Connect a server to a hub](docs/install.md#connect-a-server-to-a-hub) has the steps.

Hub and servers talk over TLS, and each one accepts only the exact key of the other. This needs no VPN, SSH tunnel, domain or reverse proxy.
Normally the hub calls the servers, so the hub can stay at home behind a router without an open port.

`access` decides on each server what the hub may do. To change it, run `sudo quibbon join-hub <id of the hub>` there again, with or without `--manage`:

| `access` | The hub can |
|---|---|
| `view` (the default) | see the server and its incidents, and run the read-only checks |
| `manage` | also ask, approve and suggest actions, only within that server's own harness, and [choose what is watched](#choose-what-is-watched) |
| `owner` | see the server, ask its AI and add notes. Everything else needs the passkey of one of `owners`, which the server checks itself. Passkeys in `approvers` are only good for approving and declining fixes, blocking addresses and taking changes back. Later, one of them can sign a new list of people, which then counts in place of both; `firstList` is the lowest number of such a list that this server takes. The people of a [client](#clients) use this at their address; your team only looks. The approval page is not online yet, so this is not ready for use |

On the page "All servers" you can ask about all of them. The LLM of the hub then uses the checks of every server, so **their results, with
log lines, go to that LLM**. What it suggests always waits for your approval.

**Groups.** With servers of several customers or places, "Put servers in groups" on that page gives each server a group. The groups are shown together, and you can ask the AI about one.
A group only sorts the page. To let a customer in, use a [client](#clients).

**Security updates on several servers.** "Look for updates" on that page asks every server with `manage` what it would install. You choose the servers,
and they follow one after the other. After each, the hub watches it for five minutes, and a new problem stops the rest. No server reboots by itself.
This works on Debian and Ubuntu, and needs at least Quibbon 0.12.0 on the servers.

**One LLM for all servers.** A server that joins a hub uses the LLM of the hub, unless it has one of its own. It still finds problems with its
own rules, runs the checks itself, and keeps its incidents. The hub only gives the answers of the LLM. So the log lines that an investigation
needs go to the hub, and to an outside service if the hub's LLM is one. With `view`, nothing that the LLM suggests runs without your approval
on the server. `hub.maxAnswersPerHour` (120) limits what each server can use.

**Websites from outside.** Once a minute, the hub visits the websites that its servers watch, from its own network, as a visitor would. That
finds what a server cannot see itself, such as a closed firewall, a wrong DNS entry or an expired certificate. A site that is down for
visitors for at least two minutes opens an incident on the page "All servers", and the hub alerts you. This needs a hub in another network
than the server. The hub only goes to public addresses. When a site fails, it first connects to one.one.one.one and dns.google to see
whether its own internet works. `"checkWebsites": false` in `hub` turns all of this off.

**When the hub is away,** each server goes on watching. Without an LLM of its own, its diagnosis waits for the hub, and after 10 minutes the
incident is marked as needing you. Alerts then only reach you if the server has its own Telegram bot, e-mail or webhook.
Such a server also tells you once when it has not heard from the hub for 10 minutes, and again when the hub is back. So give at least one server
alerts of its own. It first connects to one.one.one.one and dns.google to see whether its own internet works. `fleet.hubAwayMinutes` changes the time,
and 0 turns this off.

The hub tells you when a server is gone, and about incidents that need you on servers
without alerts of their own. Give each server its own bot, or only the hub one: two servers cannot share a bot.

## People and roles

Alone, you need nothing here: the token of the dashboard opens everything. In a team, give each person an account under "People". You choose the name and
the role, and give the person the code that appears. With it they choose their own password.

| Role | May |
|---|---|
| Viewer | see everything, and change nothing |
| Operator | also ask the AI, approve or decline fixes, block and unblock addresses, ignore problems, add notes, and start tasks |
| Administrator | also approve [commands that the AI wrote](#any-command), install updates across servers, open the terminal, decide what is watched and which messages are sent, and manage people |

The server checks the role for everything, on each way in. A new role counts at once, and whoever is removed is out at once. The audit log and the
page of each problem name who approved something.

- **The token always works,** with the rights of an administrator. So nobody can be locked out, and you can create the first account. Whoever is root on the server can read it.
- **A phone** can belong to an account, and then has its role: `sudo quibbon add-phone NAME --for ACCOUNT`. Without one it may do all that phones can.
- **Telegram** too: set `account` in `telegram` to the name of an account. Without it, the chat may do everything.
- **With a hub,** an account of the hub counts for all its servers, as far as each server lets the hub act. The dashboard of each server has accounts of its own.

There is no sign-in with the accounts of a company (SSO).

### Clients

If you look after servers of other companies, add each company as a client on the page "People" of the hub, choose its servers, and give its people accounts. They
[see only the servers of their client](docs/install.md#give-clients-a-look-at-their-servers), and change nothing, unless you let somebody approve fixes. Accounts without a client belong to your team and see all servers.

- **They see everything about their servers:** also older problems, log lines, the answers of the AI, notes, and who of your team approved what.
- **They learn nothing of the rest:** no other server or client, not the server of the hub, no questions about all servers, no weekly summary, and no list of status pages.
- **Their own servers go on as before.** Your team approves the fixes. When the AI looks at one server of a client, it gets no results from servers of another client.
- **You can let a person of a client approve some fixes,** in the menu beside the person under "People". They may then start, restart or reload one service on their own servers when Quibbon proposes it,
  each time with their passkey. [Everything else stays with your team](docs/install.md#let-somebody-of-a-client-approve-fixes), which is told of each decision.
- **A client can own its servers instead.** With `access` set to `owner`, a server does only what one of its own list of passkeys signed. There, a person who "Can approve" decides on every fix, and an "Owner"
  also chooses what runs without asking and what is watched. Your team can look, and approves nothing.
- **They can hear about their own servers,** by e-mail and as notifications in the browser: when a server is offline or back, and when a problem waits for approval, needs a person or is closed. Each person
  switches this on for themselves. It comes with the address on the internet below. All other alerts go to your team only.
- **You can set limits** for each client, in its menu under "People": how many servers it may have, and [how much the AI of the hub does for them in a month](docs/install.md#limits-for-a-client). Without
  a number there is no limit. A client can also use an API key of its own.
- **You can read what happened with each client:** who signed in, which passkeys were added, what was approved on its servers, and more. The people of the client see their own part of it, without the names of your team.
- **A trial can end by itself,** on a last day that you set. After it, the client sees no servers, and gets no alerts and no AI from the hub, until you set a later day. Nothing is deleted.
- **They can have an address on the internet,** where they sign in with a passkey and without a password. [It is separate from your dashboard](docs/install.md#open-an-address-for-clients), which stays closed.

## On your phone

The dashboard can be an app on your phone, with alerts on the locked screen. You add the phone with a QR code, and from then on your face,
finger or screen lock opens it. There you see your servers, ask the AI, and approve or decline what it suggests. Each approval asks for your
face, finger or screen lock again. It works in the network of the hub, such as your WiFi at
home, or from everywhere if the hub has a public address and you allow it. The alerts arrive everywhere. A browser on a PC can use it too.

It needs a domain name and a certificate, because phones accept nothing less. [Set up your phone](docs/install.md#set-up-your-phone) has the steps.

An alert goes through the maker of the phone's browser, such as Google, encrypted so that only your phone can read it. It names the server and
the problem, without addresses and log lines, because a locked screen can be read by others.

## Telegram

[Set up Telegram](docs/install.md#set-up-telegram) has the steps. You get alerts with buttons
to run or decline each proposal, and you can reply to an alert to ask about it. Only your chat is obeyed.

## E-mail and webhooks

Alerts can also go to e-mail and to any number of URLs. They only inform: you approve on the dashboard or in Telegram.

```json
"email": { "host": "smtp.example.com", "port": 587, "user": "me@example.com", "from": "me@example.com", "to": ["me@example.com"] },
"webhooks": [
  { "name": "phone", "url": "https://ntfy.sh/a-long-secret-topic", "format": "ntfy" },
  { "name": "team", "url": "https://hooks.slack.com/services/...", "format": "slack" },
  { "name": "home", "url": "http://homeassistant.local:8123/api/webhook/quibbon", "format": "json" }
]
```

`format` is `slack`, `discord`, `ntfy` or `json`. With `json`, the receiver gets the fields `server`, `title`, `text`, `level` (`ok`, `warning` or
`problem`) and `incident`. A webhook can have `headers`, such as `Authorization`. Put the password of the mailbox into `QUIBBON_EMAIL__PASSWORD`; the connection is always encrypted with
STARTTLS, so port 465 does not work. `sudo quibbon check` sends a test to each of them.

**Attacks** do not send a message each, because a public server is attacked all day long. They are on the dashboard, and once a day at 8:00 (the time of the
server that sends it) one summary says how many there were. Only when somebody signs in after guessing passwords, or a website may have given away a secret file, you hear at once. "Each attack right away" under
"Messages" of a server brings back a message for each.

**Too many messages?** Under "Messages" of a server, the dashboard switches them off for a kind of problem, such as updates or websites. "No messages about
this" on a problem does it for this one alone. Quibbon still finds and investigates it, and shows it on the dashboard. It tells you when messages are switched off, and always when
somebody signs in after an attack.

Alerts name your server and describe its problems, and whoever runs the receiver can read them. A topic on ntfy.sh is open to everybody who knows its name.

## Develop

You need the .NET 10 SDK, and [Node.js](https://nodejs.org) 22.18 or newer to build the dashboard. A server needs neither. This runs Quibbon on your own computer, without installing it:

```
dotnet run --project src/Quibbon -- quibbon.json --setup   # writes settings that fit this machine; look through them
dotnet run --project src/Quibbon -- quibbon.json
```

Open http://127.0.0.1:5088. The token is in the file that Quibbon names when it starts. Set `dataPath` in the settings to a folder you may
write to, because the default (`/var/lib/quibbon`, `C:\ProgramData\quibbon\data`) needs administrator rights.

`dotnet publish src/Quibbon -r linux-x64` makes the package for a server, with its installer, in `publish/`. `linux-arm64` and `win-x64` work in the
same way. `.\store-packages.ps1 <version>` moves them to `quibbon-packages` beside the repository, where `latest\view.cmd` always opens the
newest one, and `.\store-packages.ps1 -Keep 3` deletes all but the newest three. The tests:

```
dotnet test tests/Quibbon.Tests        # about two minutes: with every change
dotnet test tests/Quibbon.ServerTests  # on real servers in containers, slow: not with every change
```

To publish a version from a Windows PC, merge what belongs into it into `main`. Then:

```
.\prepare-release.ps1                                            # drafts the release notes, raises the version and commits that, after you have read it
.\release.ps1 0.55.0 -Check -KeyFile E:\release-signing-key.pem  # only looks whether all is ready: tools, sign-in, commit, notes, signing key
.\release.ps1 0.55.0 -KeyFile E:\release-signing-key.pem         # tests, builds, signs, asks once, pushes main and publishes on GitHub
.\update.ps1                                                     # runs "quibbon update" on your own Linux servers, one after the other
```

Claude Code writes the draft of the notes, if it is on the PC. Otherwise the draft is the list of the commits. It needs PowerShell 7.4 and [GitHub's command line tool](https://cli.github.com). The release stays a draft until all its files are on GitHub with the
right checksums. If it stops, run the same command again.

The dashboard is in `src/Quibbon.Web`, written in TypeScript with [Svelte](https://svelte.dev). `dotnet build` builds it too, and puts the
result into the program. The versions of its packages are fixed in `package-lock.json`, and none of them may run a script during the
installation. To work on it without a server, with invented data:

```
node docs/demo/serve.js                  # the dashboard at http://127.0.0.1:5099, as on a phone at /phone
npm --prefix src/Quibbon.Web run check # looks for mistakes in the types
npm --prefix src/Quibbon.Web test      # a second
node docs/demo/check.js                  # opens every page and dialog in a browser, half a minute
node docs/demo/shots.js                  # takes the pictures of this page again
```

The last two need Playwright (`npm install -g playwright`).

The tests of real servers need Docker. With [Testcontainers](https://dotnet.testcontainers.org), it starts a Linux server with systemd, nginx, Docker
and PostgreSQL, installs the real package on it, and tries the checks and actions there. The container is privileged, because systemd and
Docker run inside it. It does not get access to your own Docker. The first run downloads about 1 GB. If the tests stop at
the start of a container, the Docker engine does not work with Testcontainers; use Docker Desktop or a standard Docker on Linux.

## License

[AGPL-3.0](LICENSE). You may use, change and share Quibbon. If you distribute it, or let others use a changed version over a
network, you must offer them the source code under the same license. The dashboard links to it: set `RepositoryUrl` in `Directory.Build.props` to
the address of your version. The packages also contain .NET, a library for QR codes, xterm.js, Svelte, Bits UI and the font Inter, with their licenses in the folder `licenses`.

## Security

Please report holes in private. [SECURITY.md](SECURITY.md) says how.
