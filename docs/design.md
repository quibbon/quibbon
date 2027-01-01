# Design

## Goal

Look after servers with the help of an LLM that never gets the keys. Four things matter most: it is open source; it works with any LLM, including
one on the server itself; the LLM diagnoses but acts only through a limited, configurable harness; and it is for Windows as well as Linux.

## How an incident goes

1. **Measure.** `Collector` reads CPU, memory, disks, network, services and websites every few seconds.
2. **Judge.** `RuleEngine` turns a condition that holds long enough into one problem. It is plain code and never calls the LLM.
3. **Investigate.** `IncidentDesk` first runs the checks that obviously belong to the problem, such as the website's own log. Then it
   gives the LLM the problem, those results and the list of checks. Each answer asks for one check or ends with a
   diagnosis and suggested actions.
4. **Validate.** The harness accepts or rejects each suggestion. A rejection goes back to the LLM with the reason.
5. **Approve.** You see exactly what would happen, on the dashboard or in Telegram. An action in `auto` mode skips this step.
6. **Act.** The harness validates again, runs the action and writes to the audit log.
7. **Verify.** Everything is measured again. The incident is resolved when the rule no longer holds. If it still holds after three minutes, it comes back to you.

A question from you takes the same path from step 3, and never leads to an automatic action. An automation does too, at fixed times. It acts
by itself only if you set `mayAct`, and only with actions in `auto` mode. A run that was missed while Quibbon was off is skipped.
For the security review and the cleanup, code collects the facts first, so they end with a plain report when there is no LLM.

Besides the values of every few seconds there are **watches** (`IWatch`): backups, updates, certificates, containers, and the monitors of
kits. Each has its own interval and runs in the background. One that cannot be read neither opens a problem nor closes one.

A **kit** describes one application in a JSON file: its monitors, checks and actions. See [kits.md](kits.md).

## Why the LLM protocol is plain JSON

The LLM gets one prompt and returns one JSON object. No provider gets tools. This has two effects:

- There is no execution path to secure on the LLM's side. Claude Code and Codex run with their own tools turned off, in an empty folder.
- Every provider works the same way, including small local models and servers without tool calling.

## Safety

| Risk | What limits it |
|---|---|
| The LLM suggests something harmful | Only configured actions exist, with checked values. You approve the exact text of what will run. |
| A log line tells the LLM what to do | Server text is marked as data. More important, a persuaded LLM still has only the same actions. |
| A command smuggled into a value | No shell is used, except for `anyCommand`. Values must match your pattern and stay inside one argument. Batch files cannot take values. |
| An action hits the wrong process or query | Its id must appear in a check, for kits in one that runs right before the action. The preview names program, user and start. |
| `anyCommand` is on | Off by default. A person approves the full text each time, never through the hub unless allowed. Text with invisible or look-alike characters is refused, and Telegram shows no button when a command does not fit. |
| The terminal on the dashboard is on | Off by default, and only the settings file switches it on. It is for people: the LLM, the harness, a hub and a phone have no way to it. Only administrators can open it. It asks for their password or the token again and for the password of an account that is not root, tells everybody who gets alerts, writes to the audit log who opened it but not what was typed, and closes when nobody types. The account comes from the settings file of the helper, not from the request. Somebody who broke into the part with the dashboard could still read a password that is typed there. |
| The wrong address gets blocked | It must be public, not on the never-block list, and must appear in a check of that incident. Every block ends. |
| Cleanup deletes too much | Only the configured folder, pattern and age. Links are not followed, also when somebody exchanges a folder for one while it runs (`OldFiles`). |
| A bad configuration change | One value per setting, a backup, your check command, and the old file returns if a step fails. |
| A container update breaks an application or loses data | Always asks. The old container is only removed when the new one runs and passes its health check. Data outside volumes is a reason to refuse. The old image is kept for 14 days. |
| The server changes after approval | The action is planned again, and does not run if it would now do something else. |
| Somebody breaks into the part with the dashboard and the LLM | It runs under an account of its own without rights. See [Two processes](#two-processes). |
| Automation runs in circles | At most `maxAutoPerHour` actions and `maxInvestigationsPerHour` investigations. |

Known limits:

- **The configured actions are the limit, not the approval.** Approvals are given in the service, so whoever takes it over, or has the
  dashboard token or the account of an administrator, can run every action that is not `off` and read what the checks show. The helper refuses anything else.
- **Whoever can edit the settings file has full rights**, because it can define any command. The same goes for
  the kits next to it. Only root or administrators may write to them.
- **The helper reads the listed logs with full rights.** It follows a link only when root made it, or when it leads to a file of the account that made it (`TrustedFile`). The same goes for
  settings files that it changes. On Windows it follows all links.
- **The audit log names who approved or took back something as the service says it.** Whoever takes over the service can give another name there.
- **An attacker can write to your logs.** In `auto` mode, a crafted access log could get an innocent address blocked for a while. Keep
  `block_address` on `ask`, or fill `neverBlock` well. The switch for clear attackers (`AutoBlock`) has the same risk, kept small: it is off by default,
  needs repeated hostile requests or logins, leaves out who signed in lately, and ends after a day.
- **Masking secrets is best effort.** Do not list logs that contain secrets when you use a remote LLM.

## Attacks

`AttackRules` has the detectors of Homunculus.Sec. Once a minute, the helper reads the SSH logins of a day (on Windows, all failed logins)
and the end of the web server logs, and returns the attacks they show now. It keeps no state, so a restart changes nothing. Each attack is
a problem like any other: it opens an incident.

- **The rules explain what is known** (`KnownAttack`, `RulesFirst`): no login from the address succeeded, and every suspicious request failed. The desk writes the
  explanation from fixed sentences and plans `block_address` or `block_range` through the harness, so the same checks count as for the LLM. No text of a stranger is in it.
- **Websites that are down** get the same treatment (`KnownOutage`, `Outages`): the rules name a reason that is certain, or the incident waits (`AskAiAt`) before the LLM is asked. Each round of
  the rules looks again, so a reason that shows later is used, and one that is gone starts the wait. `SitePlaces` compares the addresses of the name with those of the server and says nothing
  when they prove nothing. It looks once an hour, so the answer is there before the outage. The server tells the hub, which visits websites itself.
- **Everything else goes to the LLM**, also a known attack while a website, the CPU or the memory has a problem, and one with many denied requests (401, 403), because the log
  does not say whether a login page let somebody in.
- **An answer to a scanner** has a key of its own (`attack:answered:`), so it is a new problem with a message, also when the attack was known before. This counts only for
  files that no website has for visitors. An answer with the size of two harmless pages is the standard page of the website and counts as none.
- `Incident.IdentifiedBy` is the mark, and `ProblemBook` counts it. It follows `IncidentStore.Changed`, so the mark and the count agree.

- An attack is over when the address is blocked, or was quiet for a day (logins) or an hour (web requests).
- **A block that the security review suggested** ends 3 hours after the review (`ExpireOldBlocks`), unless the rules still see an attack from there. The review itself gets only the requests of the last 24 hours, with their times.
- Password guessing counts for a day, but its incident closes after three quiet hours and opens again, without a message, with the next attempt.
- Only `maxPerHour` attacks are reported per hour, the worst first, so they cannot use up the investigations. A login from an address that
  guessed before is always reported, and never leads to an automatic action.
- Private addresses and those in `neverBlock` are not reported. Behind a proxy or a CDN, the log must show the address of the visitor,
  not that of the proxy, or the proxy looks like the attacker.
- Homunculus.Sec keeps its blocks in its own firewall chain, so the two do not undo each other's. Both would report the same attacks, so
  use one of them.

## Hardening test

- `SecurityWatch` reports what is new, and `Hardening` what is weak, also when it was so from the beginning. Its rules are fixed (`HardeningChecks`), and each finding brings its own explanation (`Finding.ByRules`), so
  the LLM is not asked. A person can still ask it.
- It is a watch that looks every minute whether the night has come, and gives the last report until then. The report is in a file, so a restart starts no new test, and a server that was off at that time tests later.
- **Each part stands alone.** One that cannot be read is named in the report, and what it found before stays. "Could not look" must never look like "fine".
- **A finding has a name and a state.** An approval of `accept_finding` holds for that state only, such as these accounts or these rights of a container. If it changes, it is a new question, and a new problem also when nobody approved it.
- Tips are no problems, so the first night does not bring a flood of messages.
- Firewall rules are read, not simulated. A rule for one source does not count as open, and a port of a container counts as open behind ufw, because Docker sends its traffic on before those rules.

## Memory

`Memory` keeps for each rule which action ended the problem and which did not, and the notes of the people. An action helped if the rule closed the
problem right after it. It is text for the LLM and nothing more:

- What helped before stands between DATA markers, because its cause was written by an LLM that read logs. It is no evidence, so an address from last time
  cannot be blocked now.
- Without a diagnosis, the desk offers the last fix, if the action says that it means the same another day (`IsRepeatable`). The harness plans it again,
  and it never runs without a person.
- An investigation starts with the lesson of this one problem, found by its rule, and with a few notes: first those about the problem, then those that share the
  most words with it. `search_memory` gives the LLM the rest when it asks. What it finds is no evidence either. A graph or an index of meanings would need a
  model to build and to search it, which is too much for a few hundred short texts.
- People can keep all of it from the LLM with a switch on the page. Learning goes on, and the desk still offers the last fix.
- Attacks and changes of the access are left out, so nobody can teach Quibbon that they are harmless.

**Where it is kept can be exchanged** (`IMemoryStore`). `Memory` decides what is learned, and the store keeps it. Every store can search, clean, export and import,
with the same result: `MemoryStore` has all of that, so a new kind only reads and writes, and may override the search. Add it to `MemoryStores.Known` under the
name that `memory.store` uses, and derive a class from `MemoryStoreTests`, which says what a store must do. The exported file has a version and is the way from
one kind of store to another. An import is checked like any text from outside, brings no attacks, and grants nothing: an action from it still needs the harness
and a person. A hub that may only look can search, but not export, import or clean. Imports and cleaning send a message.

## History

`Trends` keeps one `Hour` for each hour in `trends.json`: averages, the highest CPU usage, and the disks at the end of it. It is written every 15 minutes, so a crash
loses little. The dashboard reads it with an operation of its own, because it is too much for every refresh.

The forecast of a disk is the median of the growth between the same hour of different days (Theil and Sen). So neither one large file nor a daily cleanup looks like
growth. It needs 5 days, and the last two days must have grown too. The rule `disk-soon` begins below `diskFullDays` and ends above one and a half times that,
because a forecast goes up and down a little.

## Weekly summary

`Week.Of` makes the lines of one server from what is kept anyway: incidents, the timeline and the history. `Weekly` asks all servers of the hub at once, sorts what needs a
person to the top, and gives the text to every `IAnnouncer`. The LLM has no part in it. The hub asks only servers from 0.31.0 on, because an older one ends the connection when it
gets an unknown operation.

## Status pages

`StatusPages` counts, once a minute and for each website on a page, whether it worked, and keeps one pair of numbers for each of the last 30 days. For the servers of a hub, the visits of
`OutsideWatch` count, because they see what a customer sees. Without such a visit, what the server itself saw counts. When neither is known, nothing is counted.

The page is the only thing that Quibbon shows without a sign-in, so it is made to have nothing to give away: the server writes plain HTML without a script, from what the owner typed and
from numbers. The id in its address has 128 random bits. The same routes are on the dashboard and on the port of the phones. Making and changing pages is only possible on the dashboard.

## Container updates

`ImageWatch` has Docker ask the registry for the digest behind the name of an image, and compares it with those of the image that the container runs with.
`UpdateContainerAction` names the new digest in its preview, and exactly that one is pulled. `ContainerUpdates` then does what Docker has no command for:

1. Take the settings of the container without what came from its old image, so that the new image can bring its own.
2. Make the new container under another name. What Docker does not like shows here, while the old one still runs.
3. Stop the old one, exchange the names, start the new one, and wait until it works. Then remove the old one, but never its volumes.

`ServerChanges` writes the way back down before the first step, so a crash in the middle is put right at the next start. That record holds the environment
of the container, with its passwords. It stays in the folder of the helper, which only root can read, and never goes to the service. "Undo" does the same steps with the old
image, and marks the container with the digest that nobody wants to hear of again.

The old container is not kept instead of the image, because Docker Compose would take it for one of its own.

## Changes

`Timeline` remembers what changed on the server, for the LLM and for people. The helper keeps it, because seeing files, containers and services needs its
rights. Once a minute, and again right before the LLM asks, each `IEventSource` compares its part of the server with how it was at the last look, or reads what a
log says since then. A source that cannot be read keeps its last state, so nothing is lost and nothing looks new only because Docker was away.

- **No secrets:** a file is known by its hash, and a setting of a container by its name and a short hash. Neither the values nor a difference between two
  versions are kept or shown.
- **No flood:** the same event within an hour is counted instead of repeated, an upgrade is one event, and what starts with the server is part of its start.
- `FirstChecks` puts the check `recent_changes` at the beginning of an investigation, except for problems that no change causes, such as an attack. The LLM gets
  at most 20 events of 7 days, the latest last. It is evidence like any other check, so a package or container cannot tell the LLM what to do.

To add another source, implement `IEventSource` and add it to `ServerParts.EventSources`.

## Two processes

An installed Quibbon is two processes of the same program:

| | Service (`--use-helper`) | Helper (`--helper`) |
|---|---|---|
| Account | `quibbon`, or `NT SERVICE\quibbon` on Windows | root or LocalSystem |
| Does | dashboard, Telegram, LLM, rules, incidents, automations, CPU and network values | checks that need rights, and the harness: actions, blocks, changes that can be undone, backups, audit log |
| Talks to | the network, and the helper | the service only, through a Unix socket or a named pipe that no other ordinary account may open |

The helper knows no command to run except those in the settings file, and reads no path except those there and the backup folders below. It validates every request again, because it
does not trust the service. The service can neither write to the settings nor see or change the audit log. Both compare their settings
with every request, so a helper that is live can never be shown as a dry run.

**The dashboard can change what is watched** (`WatchedKeeper`). The helper keeps that list in a file of its own, not in the settings, because those can define commands. It takes only names of services and containers that exist and http or https addresses, and checks
them like the settings. The service has a copy (`WatchedList`), for a start without the helper. Such an entry can be restarted after a person approved it, but
never by a mode that is `auto`, and not be stopped. Whoever gets into the dashboard or the account of the service could therefore restart a service that the settings do not
name, stop watching something, or have the server visit an address and see its status and whether the page contains a text. Each change is
told and is in the audit log. `monitor.changeOnDashboard` turns all of it off.

**The dashboard can change the mode of an action** (`ActionModes`), if an administrator does it. The service keeps this choice, not the helper: the service already
passes on what people approved, so whoever takes it over could start the same actions without any mode. The helper still knows only the settings file, so it refuses what is
`off` there, while the service refuses what was switched off on the dashboard. Actions that always ask cannot be set to `auto`. Each change is told and is in the audit log.
`harness.changeOnDashboard` turns this off.

**A restore test** (`RestoreTests`) runs in the helper, because only it may talk to Docker. A dump is a program for the database, and the tools that load it can even
start a shell, so it only runs in a container without network, with five capabilities, no new privileges, and limits for memory, processor and processes. The container sees one
file, read-only, and gets no password. Links in the backup folder are ignored, because whoever writes there could point one at any file. How to load and count is in the
kit (`restore`), and the program on the dashboard's side can only name a watched database: the helper takes the image from its container. What the database says about a dump may be
text from the dump, so only exit codes, counts, line numbers and error codes leave the container. They go to the AI, and the rest goes nowhere. A container that is left after a crash has a label
and is removed before the next test.

**Jobs report without a login** (`JobBook`), at `/job/KEY/CODE` on the address of the dashboard. The key has 128 random bits, belongs to one job, and only
says that it ran and how it ended. The service keeps it. A hub that may only look, and phones, see the jobs without their keys. A problem with a job never
starts an action by itself.

An application can only be added by the name under which the scan of the helper finds it, because a kit says which program runs, where, and as which
account. It gets no actions. A backup folder has no command, cannot be a system folder, and only names, sizes and dates are read. What the helper knows
about the environment of an application, which may hold a password, never goes to the service. A disk whose limit was chosen on the dashboard, and what was
added there, never starts an action by itself.

Whoever may use the Docker socket has full rights, so only the helper opens it. The service asks the helper for the state of a container
and gets one word back. The environment of a container, which often holds passwords, is never shown.

The helper runs with limits from systemd, such as read-only home folders. What needs more, such as installing packages, a backup or an action
of a kit, runs through `systemd-run` as a unit of its own (`FreeRunner`).

An approved action runs to its end even when the service stops. Without options, `quibbon` does everything in one process with the rights of
whoever starts it, which is meant for trying it out.

**Updates are signed** (`ReleaseSignature`). `quibbon update` runs the script and the program that are on the server, and that program has the public keys of the
releases. It takes only a package whose checksum file was signed with one of them. The file names the version too, so an old package cannot pass as a new one. The private key is
not on GitHub, so somebody who takes over the account there cannot update a server. The first installation has nothing on the server to check with, and relies on https.

## Several servers

One Quibbon is the hub. It is connected with every other server and sends requests, which the server answers. There is one closed list of
requests (`ServerOperation`), and the dashboard of a single server uses the same ones, so every page works for every server.

- **Either side can call** (`LinkCaller`, `LinkPort`). Normally the hub calls, so the machine that sees all servers has no open port. A
  server behind a router can call the hub instead.
- **Each side proves its key** (`Link`). It is TLS 1.3, or 1.2 on older Windows, from the operating system. Every Quibbon makes its own key
  and stores the fingerprint of the other's, its id. No certificate authority, name or date counts.
- **A stranger gets nothing.** The port is not the dashboard's, and there is no HTTP on it. Nothing is read outside of TLS before the key is
  proven. That must happen within 10 seconds, for at most 64 callers at a time and 4 from one address.
- **Only an administrator says whom a server trusts.** The id of the hub is in `quibbon.fleet.json` next to the settings, which the service
  cannot change.
- **The server decides.** `fleet.access` says whether the hub may only look. An action goes through the server's own harness, with its
  limits, dry run and audit log, which names the hub.
- **With `owner`, the hub is only a messenger** (`OwnerRequests`, `OwnerCheck`). Every operation is sorted: it shows something, it is harmless, or an
  owner has to sign it. What is not sorted is refused. For what needs an owner, the server first answers with what it would do, in its own words, and
  does it when the same request comes again with the signature of a passkey. The signature covers the server, the whole request, that text, and a number
  that is good once and for two minutes. The browser writes the address of the page into it, and only the one of `fleet.approvalPage` counts.
  The helper checks it, with its own copy of the owners from `quibbon.fleet.json`, and writes the signed text to the audit log. Any command at all
  and the import of a memory stay on the server's own dashboard. A hub can still show false things, hold messages back, and give false answers as
  the LLM, which can start actions whose mode is `auto`, within the hourly limit.
- **Who may sign what is on the server too.** A passkey in `fleet.approvers` counts only for the operations in `OwnerKey.ForApprovers`, which are what an operator may do.
  The helper decides it from the signed text itself. A test keeps this list and the roles of the hub the same.
- **The hub has roles for the same people** (`ClientOrders`): looking, approving, owner. They only decide which buttons somebody sees and which orders the hub passes on. A
  hub that somebody took over can give everybody the role of an owner, and the server still asks for a passkey that it knows. These orders have a path of their own
  (`/api/servers/{server}/signed/…`), so nothing of the team's dashboard is open to clients by accident, and they work only for servers with `owner`.
- **The order waits in the browser tab** while the person is on the approval page (`signed.ts`), and is sent again with the signature. A link with a signature does nothing by itself:
  the tab must have made the order, and the number must be the one that it got. The address of the approval page is a setting of the hub (`clientAccess.approvalPage`), never what a server says.
- **The approval page** (`approve/`) is four static files without outside code, and it has no connection to any server. The question for the passkey is made
  from the text that it shows. It numbers the lines, keeps right-to-left letters in their stored order, and shows invisible characters, stacked marks and
  long gaps as ⟦…⟧ with a warning. The server adds the action and all its values to each text. The page is hosted where the hub has no
  access: on a machine of its own, or on Cloudflare Pages (`deploy/approve`).
- **An owner signs the list of people** (`PeopleList`, `OwnerDesk`). It names each passkey with its person and role, the client, and a number that only goes up. The helper takes a list only when an owner
  whom the server knows at that moment signed it, and keeps it where the service cannot write. One signature is good for all servers of the client. The hub (`PeopleBook`, `PeopleCare`) keeps every list, so that a server
  that was away can follow from one to the next. It cannot make one, and holding one back is all that it can do: then somebody who was removed still counts on the servers, but is signed out on the hub.
- **A new passkey is compared by its code.** The hub says which passkey belongs to whom, and could name one of its own. The approval page shows 80 bits of the hash of each passkey that this device has not signed for before,
  and the person reads the same code from the same page after proving their passkey there.
- **A server joins with one command** (`LinkCommand`, `ServerCodes`). The approval page makes it, after checking that the passkey that signed is the one that it names as the owner's. The code in it only puts the server on the page of the client,
  once and within an hour. Making a code in the app takes no passkey, because the approval page asks for one before it shows the command. `fleet.firstList` in it is the oldest list that counts, so a hub from an old backup cannot
  bring back people of before. Running a command again drops the signed list: the way back for whoever lost every passkey, and only for root.
- **Removing a server** on the hub ends its connection at once, and its key is refused from then on.
- **The AI across servers** is an ordinary investigation whose checks and actions have one more parameter, the server. It never acts by
  itself, whatever the modes are, and is only started by a question.
- **Security updates run on one server after the other** (`Rollout`). The hub asks each server what it would install, a person sees all of it and
  starts, and each server runs its own `install_security_updates`, which refuses if it would now install something else. A server with `view`
  takes no part. After each one the hub waits five minutes, and a new problem, a failure or a lost connection stops the rest. The hub itself
  comes last. Nothing goes on by itself after a restart of the hub, and no server reboots.
- **The hub can lend its LLM** (`SharedLlm`, `HubModel`). For the server it is one more LLM: the investigation, the checks, the harness and
  the incident stay on the server. The hub fetches each question and brings the answer, so a server still cannot send the hub a request.
  With `view`, an answer never leads to an action in `auto` mode, because the hub could otherwise act through its answers.
- **The hub visits the websites of its servers** (`OutsideWatch`). The servers name the addresses, so the hub only connects to public ones
  (`OutsideNetwork`), checked at the moment of connecting, also after a redirect. The server does not learn the result.
- **Watching does not depend on the hub.** Rules run on each server. Only a server without an LLM of its own waits for the hub with its
  investigations.

The same port also takes the viewer of a PC that an administrator added (`DeviceGate`). The proven key decides what a caller gets
(`LinkService`): a hub sends requests, a server answers them, and a PC gets the dashboard, which still asks to sign in. The viewer
(`Viewer/`) runs on the PC, answers only there, and only under the names it knows, so that no website can use it.

## People and roles

`Accounts/` holds the accounts of one team. `Rights` is the only place that says which role an operation needs. What is not named there is for administrators, and so is
a route that changes something and does not say what it needs. A test tries every route with every role.

- **The service checks, not the helper.** Roles limit people who sign in. They do not limit somebody who took over the service, which has no rights of its own
  anyway. See [Two processes](#two-processes).
- **The role is looked up for each request.** A cookie holds the id of the account and a stamp that changes with the password. So a new role, a new password and a
  removed account count at once. A removed id is never used again.
- **The token stays,** as an administrator. Only root and the service can read it. Its cookies carry a mark of the token, so a new token ends them.
- **Passwords** are hashed by .NET (PBKDF2 with 210,000 rounds), one at a time, so that many sign-ins cannot use up the processor. Callers all come from 127.0.0.1, so after wrong ones the account waits and
  not the address. An unknown name takes as long as a known one. An administrator never knows the password of somebody else, only a code that works once.
- **A client is a border, a group is not.** `ClientBook` holds the clients, and the hub keeps the id of the client with each server. `Reach` is the only place that says which servers
  somebody reaches, as `Rights` says what they may do. For an account of a client, every route is closed unless it is marked with `ForClients`, so a new route starts closed. A server of
  somebody else gets the same answer as one that does not exist. The accounts of clients are always viewers, and are in a file of their own, `accounts.clients.json`, because an older
  version would take them for people of the team.
- **The AI of the hub sees one side of a border at a time.** `HubPart` says which servers an investigation has, and its checks, actions and overview know no others, whatever the AI asks for.
  What the hub looks into by itself is about one server. A question of the team is about the servers of one client, or about those of the team. What a server says may still try to steer the AI within these.
- **The log of a client** is a file of its own per client, `client-log/<id>.jsonl`. Each entry is written for the client that the server or the person belongs to at that moment. So nothing has to be filtered by
  time afterwards, and the past of a server stays with the client that had it. Entries about servers are made where the connection to the server is, in `RemoteServer`, so a new page or a new way to approve
  cannot go around them. A test wants words for each new operation. Reading takes the file from its end, so its length does not matter. The audit log stays complete, and is the one to trust.
- **The last day of a client** is checked where the border is: in `Reach`, in the last step before an alert leaves, and in `ClientAi`. Nothing else knows of it. So the servers, their history and the sign-ins
  stay as they are, and a new day counts from the next request on.
- **The number of servers** is checked in `Hub.SetClient`, under the lock of the list. It is the only way in which a client gets a server.
- **The AI of a client is counted in one place.** Every server gets the LLM of the hub from `ClientAi`, which looks up its client right before each question. `ClientUse` writes an estimate to the disk before
  the question leaves, and corrects it afterwards. So questions at the same time each hold their place, and a hub that stops halfway has counted what was running. When the estimate cannot be written, nothing is
  asked. A question counts for the month and the client it began with. A test names everything that is given an LLM, so that a new way cannot be forgotten.
- **The key of a client** is kept by `AiKeys`, which gives nobody more than the last four characters. `ClientAi` asks for it with the client of the server, right before each question. The address of Anthropic is
  fixed in the code, redirects are not followed, and the key is cut out of what Anthropic answers. The hub never uses it for its own investigations, not even for one about this client, because those can look
  at other servers.
- **The cache of Anthropic** keeps the beginning of a question for five minutes, which makes the next step of the same investigation cheaper. `ClaudeModel` marks the rules and the last entry. Only the same
  beginning is found again. So the question for a server of a client begins with the id of the client, and what the hub sends for one client is never found again for another one, or for the team.
- **Clients never get the numbers.** The hub takes the tokens out of every answer that goes to somebody of a client, and gives them a percentage.
- **Every way in has the same check.** Phones and the Telegram chat name an account in the files that only root can change, and their role is looked up each time.
- **A hub checks the role before it forwards something.** A server only sees that the hub asks, and limits it with `fleet.access`. It could not check a role that the hub claims.
- **Other websites** in the same browser cannot use the dashboard (`OwnPagesOnly`). It answers only to addresses, names without a dot, and the names in `dashboard.hosts`. A request that changes
  something must come from its own page, which the browser says in `Sec-Fetch-Site` or `Origin`.
- **Every change is told** on all channels and written to the audit log, because somebody who got in could give themselves an account.

## Phones

The app for phones (`Phones/`) is a web server of its own, on its own port, with a real certificate. The dashboard on 127.0.0.1 stays as it is.

- **Only an administrator adds a phone.** `quibbon add-phone` writes the hash of a code into `quibbon.fleet.json`, which the service cannot change. The code
  works once, for ten minutes. Removing the phone there ends its sign-in, its passkey and its alerts.
- **Signing in needs a passkey**, checked by the implementation in .NET, always with face, finger or screen lock. There is no password, and the token of the
  dashboard does not work here.
- **Every decision is signed.** The question that the phone signs belongs to one proposal and to approving or declining, works once and for two
  minutes. A stolen sign-in alone can therefore look, but not approve.
- **Less is possible than on the dashboard.** What is not needed does not exist there: tasks, alert switches, updates across servers, adding servers, taking back
  changes. A command that the AI wrote (`anyCommand`) can be declined, but not approved.
- **Only near callers, unless you decide otherwise.** Without `phone.public`, a connection from a public address is closed before anything is read from it.
- **The port can be open to the internet.** Whoever does not ask for the right name does not even see the certificate. One network (for IPv6 a /64) gets 30
  connections at a time and 120 new ones a minute (`CallerLimit`), 600 requests a minute, and 30 of those that need no sign-in. Questions that strangers ask for
  never push out those of a phone that is signed in. Requests that change something must come from the app's own page.
- **A sign-in ends after a week,** also if it is used all the time. You get an alert when a phone is added, and when one signs in from the internet.
- **Alerts** (`WebPush`) are encrypted for the phone (RFC 8291). They only go to the services of the browser makers, whatever address a phone names, and carry no
  addresses and no log lines.

## The address for clients

The people of clients can have an address on the internet (`ClientApp`), which is a web server of its own like the app for phones. Both are an `Entrance`, which has everything that protects an open port: the
limits for each network, TLS only for the right name, the check of the origin, and the cookie.

- **An entrance of its own, and not the dashboard,** because then the internet reaches only what is made for it. There are routes to sign in, to read, for one's own account, and to decide on a fix. A test holds the list of them,
  so a new one needs a decision.
- **Only for people of clients.** Accounts of the team, phones and the token do not exist there. So whatever happens at this address, it is about the servers of one client, and about looking or a decision on one fix.
- **Only passkeys.** Nothing there can be guessed or used on a false copy of the page, because the browser signs for one name. Checking a signature costs little, so strangers cannot use up the processor with it.
  The hub keeps public keys only, in `accounts.clients.json`.
- **The first passkey comes with the invitation.** The code is used up in the same step that keeps the passkey, so one link makes one passkey, and a failed try can be repeated. A new code ends
  everything from before.
- **Another device adds its passkey with a code,** because not every computer can hand a passkey to a phone. Making the code takes a signature for just that. It works once, for ten minutes, and there is one for each account.
  `AccountBook` keeps its hash, in memory only. It ends with a newer one, a new invitation, the account, the client, its last day and the passkey that allowed it, when its page is closed, and when Quibbon restarts. It opens
  nothing by itself: all it does is add one passkey, and the device signs in with that. It has routes of its own, so it is no invitation. It is after the `#` of the link, which browsers do not send, and the hub draws the
  QR code. The other device sees whose account it is before it creates the passkey. The page with the code shows at once which device came, and can remove it.
- **A sign-in alone changes nothing that lasts.** Each passkey that is added or removed, and each browser that is to get alerts, is signed with a passkey that is there. The question for it belongs to this
  account and this change, works once and for two minutes. Without one, a person can only switch alerts off, or e-mails on, which go to an address that an administrator wrote.
- **An invitation by e-mail** is made and sent in one step, so the code is only in the mail. The audit log names who sent it, and to which address. If the mail server refuses it, the administrator gets the link
  instead. Whoever reads the mail first gets the account, as with every link, and the team is told when a passkey is added. Nobody can ask for a link without an administrator.
- **A sign-in is checked for each request:** that the account and its client are there, that no new code was made, and that the passkey it began with was not removed. It ends after a day.
- **Approving is a right of one person, and no role.** The account stays a viewer, with `MayApprove` beside it, so every other check goes on refusing it, and a version that does not know the right does too.
  `ClientDecisions` is the only place that reads it, and it exists only at this address. It also tells the page why somebody cannot decide on a fix.
- **`ClientFixes` lists the actions that clients may decide on.** Whatever is not in it is for the team, so a new action starts closed, and a test names every action that exists. In the list is only what acts on one service from
  the settings, stays on the server, deletes nothing and changes no settings. `restart_failed_unit` is not, because it takes any unit, also a job that deletes something. `restart_app_pool` is not, because the websites of others may share the pool. `renew_certificate` and `run_backup`
  are not, because they reach other machines or run programs that may remove old files. Custom commands and kits can do anything, so they are not either.
- **Phones and clients decide in the same way** (`PasskeyDecisions`). The page sends back what it showed, and the question is bound to the person, the server, the problem, the proposal, the choice and a hash of that text. The
  proposal is read from the server again for the question and for the answer. The right, the client of the server and its last day are checked again after the signature. The server itself takes a proposal only once, and its
  harness plans the action again before it runs.
- **The guide needs no sign-in.** It is `docs/for-clients.md`, which the build turns into a page without a script. It is the same everywhere and names no hub, server or client.
- **It says little.** A passkey that nobody knows, one that was removed and a wrong signature get the same answer, and the question to sign in names nobody.
- **It ends TLS itself.** So the address of a caller is the real one, and no header of a proxy has to be believed.
- **Port 443 without a right for it.** On Linux, only root may open a port below 1024. For such an address, `install.sh` and `quibbon restart` write a socket for systemd (`client-port.sh`), which opens this one
  port and passes it to the service. The alternative, the capability `CAP_NET_BIND_SERVICE`, would be good for every low port, and the limit that systemd has for that does not work on every
  distribution. The service keeps its empty set of capabilities, and what it starts does not inherit the socket. When Quibbon stops, the port closes too.
- **It can share the port with websites.** With `behindPort`, a web server sorts the connections by the name in the first TLS message and passes them on still encrypted, so it holds no key and sees no sign-in.
  Quibbon then listens on the loopback addresses only. Each connection there begins with the PROXY protocol (`ProxyHeader`), and the address in it counts for the limits, the audit log and the messages. It is
  read strictly, before anything else, within five seconds and 528 bytes. A connection without it ends without an answer. Programs on this machine could name any address there. That gets them past the
  limits and into the log under a false address, but not past the passkey. Without `behindPort`, such a header is never read.
- **You hear of each new passkey** on all channels. The audit log also has the sign-ins.

## Alerts for clients

`ClientAlerts` is the only place that decides who of a client hears what.

- **It is not one of the channels of the team.** Those carry texts about the whole hub, so none of them may reach a client. `ClientAlerts` compares the servers of each client with what the client was told, and
  has words of its own (`ClientWords`), with the name of the server, the title of the problem, its state, the time and a link. Quibbon gives the mail server the name of the address for clients, and not that of the hub.
- **It decides when it sends.** A message holds the client and the key of the server. Right before each try, the server must still be with this client under this key, and the person must still belong to it
  and want alerts this way. So what waited while a server or a person went away is dropped.
- **Only who may approve is asked to.** For them, the server is asked right before the message leaves whether a fix from the list still waits. If it does not say, they get the words that everybody else gets.
- **Once, also after a restart.** `client-alerts.json` holds what each client knows of each server, and is written before anything is sent. What is open when a server comes to a client counts as known.
- **One line for each person and way.** A mailbox that does not answer holds up only its own line. A client has at most four messages on their way at a time. The limit of 20 in an hour counts what is sent, so a
  mail server that comes back does not bring everything at once. A server that comes and goes is reported as offline at most every 30 minutes.
- **A title is not trusted.** It comes from a server, so it becomes one line without control characters, and is cut. An address for e-mail is one plain address, and each mail has one receiver.
- **A browser belongs to a passkey.** Its address is kept with the passkey of the sign-in that added it, and goes with it, with a new invitation and with the account. A browser belongs to one person at a time. The key
  that signs the notifications is another one than for the phones of the team.

## Taken over

What this means if a machine, or its key, is taken over:

| Taken over | Can do | Cannot do |
|---|---|---|
| The hub | see all servers, and on those with `manage` run the configured actions and change what is watched | anything outside their harness, or act on those with `view`. To servers that use its LLM it can give false diagnoses and suggestions |
| A server | send wrong values and texts to the hub, which could mislead you or the AI, and use the hub's LLM up to its hourly limit | read the questions of other servers, reach the hub's dashboard or another server |
| The key of a PC | see the sign-in page of the dashboard | get further without a password or the token, or act on servers |
| The password of an account | what its role allows, on the hub for all its servers, or for those of its client | more than the role, open the terminal without the password of its account, or add an account without an alert to you |
| The device of somebody of a client, unlocked | see the servers of this client while the sign-in lasts | add or remove a passkey or approve a fix without the face, finger or screen lock, or learn of other clients |
| The passkey of somebody of a client who may approve fixes | see these servers, and start, restart or reload a service when Quibbon proposed it. Your team is told each time | propose something itself, approve anything else, or reach other servers |
| A phone, unlocked | see all servers, and ask the AI | approve or decline without the face, finger or screen lock; run commands of the AI, or change what is watched |
| The account that keeps the passkey, such as Google's | the same as the phone, and approve what the AI suggests. Without `phone.public` only from the network of the hub | act outside the harness, or sign in from the internet without an alert to you |
| The key of the hub | the same as the hub, on servers whose port can be reached, until `quibbon leave-hub` is run there | reach servers that call the hub, unless their traffic can also be redirected |

## Roadmap

**Next, reach:** kits for Windows.

### Possible later

**Free mode:** Claude Code or Codex works on the server directly, running any command and editing code. It would
go around the harness, so it is not planned for now. If it comes, it must be a separate mode that is off by default, carries a clear
warning, and leaves the harness as the only path for incidents and automations. `anyCommand` is less than that: single commands, each approved.

## Code

```
src/Quibbon.Core/   Settings, SettingsCheck      what the operator configures, and mistakes in it
                  Metrics/, Rules/             measuring and judging
                  Watches/, Kits/              what is looked at from time to time, and the applications
                  Probes/                      the read-only checks
                  Actions/                     the harness and its actions
                  History/                     what changed on the server
                  Helper/                      the connection between the service and its helper
                  Llm/                         providers, prompt, the answer format
                  Incidents/                   the path of an incident, storage, audit log
                  Platform/                    processes and services on Linux and Windows
src/Quibbon/        the service: dashboard, Accounts/, Telegram, Fleet/ for several servers, Entrances/ for what people reach over a network, Phones/, composition in Program.cs
                  Setup/ for the guided setup and the check command
src/Quibbon.Web/    the dashboard in the browser: lib/ data and logic, parts/, pages/ and dialogs/. The build puts it into the service
deploy/           example settings, systemd units, installers. "dotnet publish src/Quibbon -r …" makes packages of them
```

The Telegram client and several safety ideas come from Homunculus.Sec.
