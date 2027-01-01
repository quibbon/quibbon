# Install Quibbon on a server

You need administrator rights on the server. It needs neither .NET nor the source code.

**With one command, on the server itself.** On Linux:

```
curl -fsSL https://github.com/quibbon/quibbon/releases/latest/download/get.sh | sudo sh
```

On Windows, in a PowerShell that was started as administrator:

```
irm https://github.com/quibbon/quibbon/releases/latest/download/get.ps1 | iex
```

It downloads the newest package for this server, checks it, and starts the installer for [Linux](#linux) or [Windows](#windows). The
first time, it also shows how to [add the server to your hub](#connect-a-server-to-a-hub). On a server that already has Quibbon, the same command
updates it and keeps the settings and data. Nothing changes when the newest version is already there, or a newer one.

An update must be signed with a key that the installed Quibbon already knows. `sudo quibbon update` uses the script that is on the server, so not
even somebody who takes over the GitHub account can give out a false update there. The first installation has only the checksum, which comes from the
same place as the package: it finds a broken download, and not a release that somebody has tampered with. The same goes for a script that you download again for an update. To read the
script first, download it, look at it, and run it with `sudo sh get.sh` or `./get.ps1`.

| Option on Linux | On Windows | What it does |
|---|---|---|
| `--yes` | `-Yes` | asks nothing and sets no LLM |
| `--hub ID` | `-Hub ID` | also lets the hub with this id look at the server, and shows the line to paste into its dashboard |
| `--manage` | `-Manage` | together with the hub: it may also approve actions |

```
curl -fsSL https://github.com/quibbon/quibbon/releases/latest/download/get.sh | sudo sh -s -- --hub ID
& ([scriptblock]::Create((irm https://github.com/quibbon/quibbon/releases/latest/download/get.ps1))) -Hub ID
```

**From a server of your own:** put the packages with their `.sha256` and `.sha256.sig` files and `latest.txt` there, and set `QUIBBON_FROM` to the address of that folder.

**With a package,** which you download from the [releases](https://github.com/quibbon/quibbon/releases):

| Server | Package |
|---|---|
| Linux with systemd, on Intel or AMD | `quibbon-<version>-linux-x64.tar.gz` |
| Linux with systemd, on ARM (not tried on a real server) | `quibbon-<version>-linux-arm64.tar.gz` |
| Windows Server or Windows, 64 bit (the installer was not tried on a real server) | `quibbon-<version>-win-x64.zip` |

To compare one with its checksum, download the `.sha256` file too and run `sha256sum -c quibbon-<version>-linux-x64.tar.gz.sha256`. On Windows,
`Get-FileHash` shows the checksum. An installed Quibbon also checks the signature, when the file with the ending `.sha256.sig` is there too:
`/opt/quibbon/quibbon --verify-release=quibbon-<version>-linux-x64.tar.gz`

**From the source code,** with the .NET 10 SDK and [Node.js](https://nodejs.org) 22.18 or newer. The package appears in `publish/`:

```
dotnet publish src/Quibbon -r linux-x64
```

## Linux

```
scp quibbon-0.40.0-linux-x64.tar.gz my-server:
ssh my-server
tar xzf quibbon-0.40.0-linux-x64.tar.gz
sudo sh quibbon-0.40.0-linux-x64/install.sh
```

The installer

1. looks at the server: services, Docker containers, websites, logs, a local Ollama;
2. writes the settings to `/etc/quibbon/quibbon.json`, **in dry run**: Quibbon shows what it would do and changes nothing;
3. starts two services: `quibbon`, with an account that has no rights, and `quibbon-helper`, which carries out the configured actions;
4. asks which AI to use, if any (`--yes` asks nothing and sets none, and a server that joins a hub uses the AI of the hub);
5. tries everything and shows what does not work.

Afterwards there is one command:

| Command | What it does |
|---|---|
| `sudo quibbon check` | tries services, websites, logs, helper, LLM, Telegram, e-mail and webhooks. The last two get a test message |
| `sudo quibbon kits` | lists the [kits](kits.md) for applications, checks your own, and proposes those that fit this server |
| `sudo quibbon edit` | opens the settings, checks them and restarts Quibbon |
| `sudo quibbon token` | shows the token for the dashboard |
| `sudo quibbon status`, `sudo quibbon logs` | show how Quibbon itself is doing |
| `sudo quibbon join-hub`, `sudo quibbon leave-hub` | connect the server to a hub, see [below](#connect-a-server-to-a-hub) |
| `sudo quibbon add-phone NAME`, with `--for ACCOUNT` | lets a phone open the dashboard, see [below](#add-the-phone) |
| `sudo quibbon add-device`, `sudo quibbon remove-device` | let a PC open the dashboard, see [below](#open-the-dashboard-from-your-pc) |
| `sudo quibbon update` | downloads and installs the newest version, if this is not it |
| `sudo quibbon uninstall` | removes Quibbon and its firewall blocks; with `--purge` also its settings and data |

Then [open the dashboard from your PC](#open-the-dashboard-from-your-pc).

## Windows

**The installer for Windows is experimental: nobody has tried it on a real Windows server yet.** It starts in dry run like on Linux, but it does create two services, an account for one of
them, a source in the event log and two folders. Try it on a server that you can do without, and please report what goes wrong.

Unpack the zip file. In an administrator PowerShell, in that folder:

```
Unblock-File *.ps1
./install.ps1
```

That is what the command for Windows above does by itself. The installer does the same as on Linux. The settings are in `C:\ProgramData\quibbon\quibbon.json`. After a change, run
`& "$env:ProgramFiles\quibbon\quibbon.ps1" restart`. The same script knows `check`, `kits`, `id`, `join-hub`, `leave-hub`,
`add-device`, `add-phone`, `remove-device` and `update`.
`uninstall.ps1` removes Quibbon, and with `-Purge` also its settings and data.

## After the installation

1. **Look through what is watched**, under "Watched" on the dashboard, and through the settings. The setup adds what it finds, not what matters to you.
   Remove what Quibbon should not watch or restart.
2. **Add your own address** to `harness.firewall.neverBlock`. The setup adds the one you are connected from over SSH.
3. **Set keys outside the settings file**, in `/etc/quibbon/quibbon.env` on Linux or as system environment variables on Windows:
   `QUIBBON_LLM__APIKEY`, `QUIBBON_TELEGRAM__TOKEN`. On Linux, `sudo quibbon set-ai` and `sudo quibbon set-telegram` do it for you.
4. **Watch it for some days.** When its proposals make sense, set `harness.dryRun` to `false`. Each action still asks you first.

## Open the dashboard from your PC

The dashboard is not on the network. The viewer on your PC reaches it over a connection on which both sides prove their keys, and opens it
in your browser. The viewer is the same program as Quibbon, and needs no installation and no administrator rights.

1. Unpack the package on your PC. On Windows, double-click `view.cmd`. On Linux, run `./quibbon --view`. The browser opens and shows a
   command.
2. Run that command on the server: `sudo quibbon add-device <name of the PC> <id>`. On Windows:
   `& "$env:ProgramFiles\quibbon\quibbon.ps1" add-device <name of the PC> <id>`.
3. Open TCP port 5089 in the firewall of the server, if it is not open yet. At home, open it for your home network only, such as
   `sudo ufw allow from 192.168.1.0/24 to any port 5089 proto tcp`.
4. Paste the line that the command showed into the viewer, and select the server. The dashboard asks for its token once
   (`sudo quibbon token`).

Afterwards, starting the viewer is enough. Every server has a name of its own there, such as `http://home.localhost:5087`.

**If a PC is lost,** run `sudo quibbon remove-device <name of the PC>` on every server that knows it. That also ends its open connections.
Whoever uses your account on the PC can use the viewer, so lock the screen.

**Without the viewer,** you can use an SSH tunnel, but the viewer is safer. Browsers send the sign-in for 127.0.0.1 to every port, so with two tunnels at the same time, somebody who took over one
server could get your sign-in for the other. In the viewer, each server has a name of its own, and that cannot happen. For a tunnel, run `ssh -L 5088:127.0.0.1:5088 my-server` on your computer, with the name you use for the server with ssh, and open
http://127.0.0.1:5088. For a second server at the same time, use another port of your computer: `ssh -L 5090:127.0.0.1:5088 other-server`
and http://127.0.0.1:5090.

## Add the people of your team

Sign in with the token, open "People" and choose "Add a person". [People and roles](../README.md#people-and-roles) says what each role may do. Give the
person the code that appears. On the sign-in page they choose "I have a code", and then a password. The code works once, for three days. Each of
them also needs a way to the dashboard, such as [the viewer](#open-the-dashboard-from-your-pc) on their PC.

- **A forgotten password:** in the menu beside the person, choose "Forgotten password". The old one ends at once, and you get a new code.
- **After five wrong passwords,** the account has to wait, at first for a minute and at most for 15. You get an alert. The token never has to wait.
- **When nobody can sign in any more,** `sudo quibbon token` shows the token, which always works.
- **A new token,** for example when somebody who knew it has left: delete `/var/lib/quibbon/dashboard-token` and run `sudo quibbon restart`. Whoever signed in with the old one is out.

Wrong passwords make an account wait, so somebody who can open the sign-in page can keep a person out for a while. The token still works then.

## Give clients a look at their servers

This needs a [hub](#connect-a-server-to-a-hub). A client is a company whose servers you look after. Its people see only its servers, and can only look. You can [let some of them approve fixes](#let-somebody-of-a-client-approve-fixes).

1. Open "People" on the dashboard of the hub, as an administrator, and choose "Add a client". Enter its name and tick its servers.
2. In the menu beside the client, choose "Add a person", and give the person the code that appears.
3. Sign in as such a person once yourself, and look at what they see.

Good to know:

- **Look at a server before you give it to a client.** Its people also see older problems with their log lines, the notes for the AI, and the names of your team in the history.
- **A new server belongs to nobody,** so no client sees it until you choose it. The server of the hub itself cannot be given to a client.
- **From one client to another,** a server goes in two steps: take it from the first, then give it to the second. The history of the server goes with it.
- **An account stays with its client.** For somebody who changes sides, remove the account and add a new one.
- **To remove a client,** remove its people and take away its servers first.
- **They need a way in.** Either they reach the dashboard as your team does, or you [open an address for clients](#open-an-address-for-clients) on the internet.

### Limits for a client

In the menu beside a client under "People", choose "Limits". Everything there is optional, and empty means no limit.

- **Servers at most.** The client then gets no further server. If it has more already, it keeps them.
- **AI of the hub in a month.** One amount for all servers of the client together, for investigations, tasks and questions. A server with a model of its own does not use it. 0 means that the hub gives
  this client no AI.
  - A month begins on the first day at midnight, in UTC. What is left over does not go on to the next one.
  - At 80%, your team and the people of the client are told, once. When all is used, your team is told, and the AI stops. Problems are still found, shown and told, and the page of each one says why there
    is no answer. "More for this month only" lets the AI go on.
  - The people of the client see a percentage and the day on which it starts again, and no amounts.
  - The hub asks before each question to the model, not for each investigation. A question that has begun is finished, so the end can be a little above the amount.
- **A key of the client.** A client can pay for its AI itself, with an API key of Anthropic. You set it in the same menu, or somebody of the client does under "Your account" at the
  [address for clients](#open-an-address-for-clients), where they confirm it with their passkey. Quibbon tries it with one small question first.
  - The servers of this client then use the key, and no others do. Their use does not count for the monthly amount.
  - When the key fails, their problems say so, and your team is told once. The AI of the hub does not step in.
  - The key goes only to `api.anthropic.com`. It is in the file `client-ai-keys.json` in the data folder of the hub, which only the service and root can read. Nobody sees it again on a page: only the last
    four characters are shown. If you copy the data folder for a backup, the key is in there.
  - The model is the one of the hub if the hub uses the API of Anthropic too, or else Claude Haiku. `hub.clientKeyModel` sets another one.
- **What happened.** In the menu of a client, administrators read who signed in, which passkeys and invitations were made, who changed the limits or the AI key, which servers were added or taken away, and who approved what on them.
  The people of the client find their part under "Your account": no names of your team, no addresses, no limits, and nothing from before a server was theirs.
  The log begins with the version that brought it. What somebody approves on the dashboard or phone of the server itself, and not on the hub, is only in the audit log of that server.
- **Last day with access.** For a trial, for example. Your team hears of it 7 days and 1 day before, and the people of the client 7 days before. After the day, in UTC:
  - the people of the client can still sign in, and read that their access has ended. They see no servers and get no alerts.
  - the hub gives their servers no AI, also not with a key of the client. The servers go on watching themselves, and your team sees and hears everything.
  - nothing is deleted. When you set a later day, or none, everything is back at once.
  - The page tells people to ask those who look after their servers. To name an address there, set `"contact": "help@example.com"` in `clientAccess`.
- **What counts** is the use as it is paid, not the plain number of tokens. The settings of the hub can change it, because it follows the prices of one model, Claude Haiku 5.5:

  ```json
  "hub": { "aiCounting": { "input": 1, "output": 5, "cacheRead": 0.1, "cacheWrite": 1.25, "cacheWriteLong": 2, "longFrom": 100000, "longFactor": 5 } }
  ```

  Each number says how much one token counts: read, written, read from a cache, kept in a cache for 5 minutes, and for an hour. When everything that the model reads for one answer is over `longFrom` tokens,
  the whole answer counts `longFactor` times. Compare this with the prices of your model. For one without such a step, set `longFactor` to 1. When a model does not say what it used, Quibbon estimates it
  and the page says so. An answer that fails after the question was sent counts too, and one that the model refused does not.
- **Investigations across servers,** which only your team can start, count for no client. When the hub finds that a website of a client cannot be reached from outside, looking into it counts for that client.

## Open an address for clients

The people of your clients then see their servers from everywhere, without a VPN or a tunnel. The address is separate from your dashboard, which stays as closed as it is. They sign in with a
passkey, so with their face, finger or screen lock. There is no password. Your team, its phones and the token of the dashboard cannot sign in there.

It is best to do this on a hub that you use for clients only, without servers of your own on it. It needs a public address, and a domain where you can add DNS records. In the
examples, the address is `care.example.com`. Choose the name well: passkeys belong to it, so with another name everybody needs a new link.

1. **DNS.** Add an A record for `care.example.com` with the public address of the hub. Add an AAAA record only if IPv6 works there too.
2. **Firewall.** Open TCP port 443 for the clients, and port 80 for the certificate, also in the firewall of the provider if there is one. Leave the port of the dashboard, 5088, closed. Examples
   for Linux and for Windows:
   ```
   sudo ufw allow 443/tcp
   New-NetFirewallRule -DisplayName quibbon-clients -Direction Inbound -Protocol TCP -LocalPort 443 -Action Allow
   ```
   If a web server on the hub already uses port 443, [share it](#share-port-443-with-websites), or take another one, such as 5444, here and in the address in step 4. The people of your clients do not
   have to type it, because it is in their link.
3. **Certificate.** certbot gets it, and renews it by itself. After each time it copies the files to where Quibbon may read them:
   ```
   sudo apt install certbot
   sudo certbot certonly --standalone -d care.example.com --deploy-hook 'install -m 0640 -o root -g quibbon "$RENEWED_LINEAGE/fullchain.pem" /etc/quibbon/clients.crt && install -m 0640 -o root -g quibbon "$RENEWED_LINEAGE/privkey.pem" /etc/quibbon/clients.key'
   ```
   If a web server already uses port 80, use `--nginx`, `--apache` or `--webroot` in place of `--standalone`. Quibbon reads a renewed certificate by itself, and tells you if one is about to end.
4. **Settings.** Run `sudo quibbon edit` and add this above `"telegram"`. The hub needs `"hub": { "enabled": true }` too:
   ```json
   "clientAccess": { "url": "https://care.example.com", "certificate": "/etc/quibbon/clients.crt", "key": "/etc/quibbon/clients.key" },
   ```
   Do not put a web server or another proxy in front, except [in this way](#share-port-443-with-websites). Quibbon answers the callers itself, and counts the attempts of each network.
   When you save, Quibbon checks the settings and restarts. If another program has the port, it names that program and goes on with the settings from before.
5. **Check.** `sudo quibbon check` tells whether the certificate fits, and whether the address answers on the hub. Then open it on a phone without your Wi-Fi, to see that the firewalls let it through.
6. **Invite somebody.** Under "People", add a person to a client, and send them the link that appears. If the hub [sends e-mail](../README.md#e-mail-and-webhooks) and you enter an address, it can send the link itself, and then nobody else sees it. It works once, for three days. They open it, create a passkey on their device, and are signed in.
   You get a message when they did. [A guide for them](for-clients.md) is at the same address, under `/guide`, and the page and the e-mail link to it. It explains passkeys, other devices, lost devices, alerts and approving.

Good to know:

- **A port below 1024** on Linux is opened by systemd, which hands this one port to Quibbon. The service gets no right for it. `quibbon edit`, `quibbon restart` and an update set this up, and take it away
  when `clientAccess` is gone or has a higher port. So after a change by hand, use `sudo quibbon restart` and not `systemctl restart quibbon`.
- **Alerts for the people of a client** are about its own servers only: a server is offline or back, a problem waits for approval, needs a person, or is closed. Problems that you silenced stay silent. Each
  person switches them on under "Your account", and nobody else can. In the menu beside a person, "E-mail for alerts" takes an address. It works when [`email`](../README.md#e-mail-and-webhooks) is
  in the settings of the hub, whose `to` list stays the one of your team. The mails come from the address in `from`. Notifications need no settings, and on an iPhone or iPad the page has to be on the home screen.
- **What a client is not told:** what was open before the server became theirs, log lines, the answers of the AI, and anything about other servers. Nobody gets more than 20 e-mails and 20 notifications in an
  hour. Then one more says that there is more on the page. If an e-mail cannot be delivered, you see why under "People".
- **More devices.** Under "Your account", "Add another device" shows a QR code after the person confirmed with a passkey they have. The other device scans it and creates a passkey of its own, and the ones from
  before go on working. The code works once, for ten minutes, and ends when the person closes it. "Add a passkey" is for a security key, or for a phone that the browser reaches itself. Each person can have 10
  passkeys, and confirms each change with one of them. You get a message for each device that is added.
- **A password manager** in the browser may offer to keep a new passkey. Then the passkey works on every device where the person uses that password manager. Otherwise, they choose the device itself.
- **If somebody loses the device,** choose "Lost passkey" in the menu beside the person. All their passkeys and sign-ins end at once, and you get a new link for them.
- **A sign-in lasts a day,** also when it is used all the time.
- **Who had a password before** needs a new link once, with "Forgotten password" in the same menu.
- **The audit log** has each sign-in, each code for another device, each passkey that was added or removed, and who switched alerts on or off, with the address it came from.
- **Before you go back to an older version** of Quibbon, remove `clientAccess` from the settings, because versions that do not know it do not start with it.

### Let somebody of a client approve fixes

This needs the [address for clients](#open-an-address-for-clients). Under "People", choose "Can approve" beside the person, or in "Add a person". Nobody has this right at first, and "Can look"
ends it at once. Then:

- **They decide on three kinds of fixes,** when Quibbon proposes one for a problem on a server of their client: start a service or container, restart one, or have a web server reload its configuration. It must
  be one that the settings of that server list.
- **Everything else is for your team.** Whenever they cannot approve a fix, the page says why. For your team are commands that the AI wrote, updates, reboots, stopping something, deleting files, blocking addresses, backups, certificates, kits and your own commands.
  Services on which more depends are for your team too, such as Docker, the network, the firewall and SSH.
- **They read first what will be done and what it does to visitors.** Then they confirm it with their passkey, each time. The confirmation is good for exactly that, once and for two minutes. If the fix changed or somebody else
  decided meanwhile, nothing is done, and the page says why.
- **The limits of the server stay.** On a server with `fleet.access` set to `view`, only its own dashboard approves. In a dry run, nothing is changed.
- **You hear of each decision** on all your channels: who of which client, what, on which server, and how it ended. It is in the audit log of the hub and in "What happened" of the client too, with the name of the person.
- **Their alerts** say when a fix waits for them. Whoever may not approve reads that it waits for approval.
- **They cannot** ask the AI, undo something, write notes, start tasks or ignore a problem.

An older version of Quibbon does not know this right, so there these people only look.

### Let clients add servers and people themselves

An owner of a client does both on the address for clients, and your team need not do anything. Their servers trust only their own passkeys, and you can look at them. This needs:

1. **An owner.** Add the first person of the client under "People" with the role "Owner". They add everybody else.
2. **The approval page** where the hub has no access: on another machine (`deploy/approve/Dockerfile`), or on Cloudflare Pages (`deploy/approve/cloudflare.ps1` makes the folder to upload). In its `settings.js`, `app` is the address for clients, `domain` is the domain above both pages, and `hub` is the hub
   with its address and id, as `hub.example.com:5089/ID`. The hub names the page in `clientAccess.approvalPage`.
3. **One domain for both,** such as `app.example.com` and `approve.example.com`. Then one passkey is good for signing in and for approving.
4. **Servers that call the hub.** Set `"acceptCalls": true` for `hub`, and open TCP port 5089 on the hub. The servers of clients open no port.

- **Two clients may use the same name** for a server or a person, and neither hears of the other. Your team sees the second server called `web1` as `web1.2`.
- **How many servers a client may have** is under "Limits" of the client.
- **You hear of each server** that a client adds or removes. Who changed the people is in "What happened" of the client and in the audit log.
- **The passkeys of clients are made again once** when you set an approval page below the same domain, because passkeys belong to one domain. Make a new link for each person then.
- **Nobody of your team can put a person on the list of a server.** A new link from you lets somebody sign in, and the server still knows only the passkeys that an owner signed.

### A hub only for customers

When customers look after their servers themselves, give them a hub of their own, on its own machine and with its own key. Do not use the one that looks after your servers. Set up what the section above says, and add:

```json
"hub": { "enabled": true, "acceptCalls": true, "forCustomers": true },
```

- **Your team sees only** the name of each server, whose it is, whether it is connected and its version of Quibbon. It gets no messages about these servers, except that one has an old Quibbon.
- **An owner can let your team look** for 1, 7 or 30 days, under "People". You can change nothing on their servers, also not then. The customer sees under "What happened" when one of you looked.
- **You invite the first owner** of each customer. As soon as they have a passkey, they decide who else belongs there. From then on, you can only remove somebody, or send a new link by e-mail to
  somebody who lost every passkey. Only that person gets the link, it ends the old passkeys, and it is in "What happened". Without an e-mail address, another owner makes the link. So a customer needs two owners, or
  one with an e-mail address. Otherwise, remove the client and its servers, and begin anew.
- **Only the customer chooses its AI key,** because the questions with pieces of logs go to whoever has the account of the key.
- **Such a hub has no servers of your own,** besides itself. Servers that were given to clients on another hub do not move here. Their owners add them with the command of the approval page.
- This is about what your team does in its daily work. Whoever is root on the hub could change the program, and then read what the servers show. Changing something on them still takes the passkey of an owner.

### Back up a hub, or move it to another machine

`sudo quibbon backup FILE` writes the settings and all data into one file. Quibbon stops for some seconds meanwhile, and the servers connect again by themselves. The file has the key of the hub and all other
secrets, so encrypt it before it leaves the machine. With `-` in place of the file it goes to another program:

```
sudo quibbon backup - | age -r YOUR-PUBLIC-KEY > hub.age
```

To restore it, install Quibbon on the machine, in the same version or a newer one, and run `sudo quibbon restore FILE`. If Quibbon does not run with it, everything goes back to how it was. To move a hub:

1. Install Quibbon on the new machine, and copy there what the settings name outside of `/etc/quibbon`, such as certificates.
2. Make the backup on the old one, and switch Quibbon off there: `sudo systemctl disable --now quibbon`.
3. Restore it on the new one, and open the same ports.
4. Let the name of the hub lead to the new machine. The servers know the hub by its name and its key, so they come by themselves, and nothing is done on them.

After an older backup, people who were removed since can sign in on the hub again, so look through them. The servers keep the newest list of people that an owner signed, so nobody gets back the right to approve that way.

### Share port 443 with websites

If nginx on the hub has port 443 for websites, both can use it. nginx looks only at the name that a caller asks for. It passes the connections for `care.example.com` on to Quibbon without opening them, and tells
it who the caller is. So the certificate, the key and the limits for each network stay with Quibbon.

1. **The module.** nginx needs its `stream` module. On Debian and Ubuntu it is a package of its own: `sudo apt install libnginx-mod-stream`.
2. **Quibbon.** Do the steps above, with one more setting. Then Quibbon does not open port 443, but only 5444 on 127.0.0.1 and ::1, where nobody from outside reaches it. The `url` stays without a port.
   Do not open 5444 in a firewall.
   ```json
   "clientAccess": { "url": "https://care.example.com", "behindPort": 5444, "certificate": "/etc/quibbon/clients.crt", "key": "/etc/quibbon/clients.key" },
   ```
3. **The websites.** In each `server` block that listens on 443, also for IPv6, replace these `listen` lines. The other lines tell the website who its real callers are, and keep 8443 out of its addresses:
   ```
   listen 127.0.0.1:8443 ssl proxy_protocol;
   set_real_ip_from 127.0.0.1;
   real_ip_header proxy_protocol;
   port_in_redirect off;
   ```
   If an app behind nginx reads the port of the server, as PHP does with `SERVER_PORT`, tell it 443.
4. **The names.** Add this at the end of `/etc/nginx/nginx.conf`, outside of `http`:
   ```
   stream {
       map $ssl_preread_server_name $behind {
           care.example.com  127.0.0.1:5444;
           default           127.0.0.1:8443;
       }
       server {
           listen 443;
           listen [::]:443;
           ssl_preread on;
           preread_timeout 10s;
           proxy_protocol on;
           proxy_pass $behind;
       }
   }
   ```
5. **Check.** Run `sudo nginx -t && sudo systemctl reload nginx`, open one of your websites, and then run `sudo quibbon check`. It tries the port behind nginx, and then the way through nginx.

Good to know:

- **Every connection to 5444 must begin with the PROXY protocol,** version 1 or 2. Without it, Quibbon ends the connection. Without `behindPort`, it never reads one, so nobody from outside can claim another address.
- **Change every website.** If one keeps its line `listen 443`, `nginx -t` finds no mistake, but nginx goes on with the settings from before, and does not start any more after a restart. Then
  `/var/log/nginx/error.log` says that the address is already in use.
- **To go back,** take the `stream` block and the lines in the websites out again, and `behindPort` out of the settings.

## Choose the AI

On Linux, `sudo quibbon set-ai` shows the choices, asks only what the chosen one needs, and lets it answer a question. When there is no answer, the settings stay
as they were. The installer asks the same on a new server. With a hub, do this on the hub only: the servers that joined it use its AI, unless they have one of their own.

- **Claude.** Paste a token for your subscription, or an API key. For the token, Quibbon uses Claude Code, which has to be installed on the server for all
  accounts, for example in `/usr/bin`. Run `claude setup-token` on any computer to get the token. It is valid for a year and belongs to the person who made it.
  An API key of the [Claude Console](https://platform.claude.com) is paid by use, needs no Claude Code, and is the better one for a team. `sudo quibbon set-claude`
  goes straight to this choice.
- **Codex.** It has to be installed on the server for all accounts too. The command signs it in for the account of Quibbon, with your ChatGPT account and a code that you
  enter in the browser of any computer, or with an API key of OpenAI. Codex keeps this sign-in in `/var/lib/quibbon/.codex`. To take it back, run
  `sudo rm -r /var/lib/quibbon/.codex`.
- **A local model** of the Ollama on this server. No log leaves the server. The command also looks how much the model can read at once, and tells you when that is too little.
- **Any other address** with the interface of OpenAI, for example Ollama or LM Studio on a computer in your network. Other computers can only reach Ollama after you set
  `OLLAMA_HOST=0.0.0.0` there. It has no password, so let only this server in, with the firewall of that computer.
- **The AI of the hub,** or none.

Keys are kept in `/etc/quibbon/quibbon.env`, which only root can read. Run the command again to change anything. [Choose the LLM](../README.md#choose-the-llm) explains
the settings behind it, which you change by hand on Windows, and shows which local models are good enough.

## Set up Telegram

Every server with Telegram needs a bot of its own, because two programs cannot share one. A server that has joined a hub can go without: its reports and
problems then come from the hub.

On Linux, run this and follow it. It asks for the token of the bot without showing it, finds your chat, sends a test message and restarts Quibbon:

```
sudo quibbon set-telegram
```

**By hand, and on Windows:**

1. In Telegram, write `/newbot` to @BotFather. It gives you the token of the bot. Whoever has it can write as the bot, so keep it to yourself.
2. Open the new bot and press Start. A bot cannot write to you before that.
3. On the server, put the token as a line into `/etc/quibbon/quibbon.env`, with `sudo nano /etc/quibbon/quibbon.env`:
   ```
   QUIBBON_TELEGRAM__TOKEN=<the token>
   ```
   On Windows, set it as a system environment variable.
4. Find your chat id. This shows the message from step 2, and the number after `"chat":{"id":` is yours. It is the same for every bot:
   ```
   sudo sh -c '. /etc/quibbon/quibbon.env; curl -s "https://api.telegram.org/bot$QUIBBON_TELEGRAM__TOKEN/getUpdates"'
   ```
5. Run `sudo quibbon edit` and set `chatId` in `telegram` to that number.
6. `sudo quibbon check` tells whether the bot can write to you. Then send `/status` to the bot.

If the chat belongs to somebody with an [account](#add-the-people-of-your-team), set `account` in `telegram` to its name. Then the chat may do what the role of
that person allows, and nothing once the account is removed. It still receives the messages.

## Set up your phone

Do this on the hub, or on your only server. You need a domain where you can add DNS records. In the examples, the hub is `sre.example.com`.

First get the address and the certificate, in one of two ways. The remaining steps are the same.

### On a server with a public address

The app then works from everywhere.

1. **DNS.** Add an A record for `sre.example.com` with the public address of the server. Add an AAAA record only if IPv6 works there too.
2. **Firewall.** Open TCP port 5443 for the app, and port 80 for the certificate, also in the firewall of the provider if there is one. Use a port above
   1023 for the app, because Quibbon has no rights for the lower ones.
3. **Certificate.** certbot gets it, and renews it by itself. After each time it copies the files to where Quibbon may read them:
   ```
   sudo apt install certbot
   sudo certbot certonly --standalone -d sre.example.com --deploy-hook 'install -m 0640 -o root -g quibbon "$RENEWED_LINEAGE/fullchain.pem" /etc/quibbon/phone.crt && install -m 0640 -o root -g quibbon "$RENEWED_LINEAGE/privkey.pem" /etc/quibbon/phone.key'
   ```
   If a web server already uses port 80, use `--nginx`, `--apache` or `--webroot` in place of `--standalone`. Quibbon reads a renewed certificate by
   itself, and tells you if one is about to end.
4. **Settings.** Run `sudo quibbon edit` and add this above `"telegram"`. `public` lets callers from the internet in:
   ```json
   "phone": { "url": "https://sre.example.com:5443", "certificate": "/etc/quibbon/phone.crt", "key": "/etc/quibbon/phone.key", "public": true },
   ```

Go on with [adding the phone](#add-the-phone).

### At home

The phone reaches the hub in the same network, such as your WiFi. Requests from the internet are refused, so do not open the port on your router. In
the examples, the hub has the address 192.168.1.10.

1. **DNS.** Add an A record for `sre.example.com` with the address of the hub in your network, 192.168.1.10. Give the hub a fixed address in your
   router. Some routers refuse names that lead to private addresses ("DNS rebind protection"). If the name does not work at home, add it as an
   exception there.
2. **Certificate.** The hub cannot be reached from the internet, so the certificate comes through a DNS record. A tool such as
   [acme.sh](https://github.com/acmesh-official/acme.sh) gets and renews it, if it knows your DNS provider. If it does not, its
   [DNS alias mode](https://github.com/acmesh-official/acme.sh/wiki/DNS-alias-mode) needs only one more record there, made once by hand.
   Prepare the files so that only root and Quibbon can read them, and let the tool copy into them, as root:
   ```
   sudo install -m 0640 -o root -g quibbon /dev/null /etc/quibbon/phone.crt
   sudo install -m 0640 -o root -g quibbon /dev/null /etc/quibbon/phone.key
   acme.sh --install-cert -d sre.example.com --fullchain-file /etc/quibbon/phone.crt --key-file /etc/quibbon/phone.key
   ```
   Quibbon reads a renewed certificate by itself, without a restart.
3. **Settings.** Run `sudo quibbon edit` and add this above `"telegram"`:
   ```json
   "phone": { "url": "https://sre.example.com:5443", "certificate": "/etc/quibbon/phone.crt", "key": "/etc/quibbon/phone.key" },
   ```
4. **Firewall.** Open the port for your home network only, such as `sudo ufw allow from 192.168.1.0/24 to any port 5443 proto tcp`.

### Add the phone

1. **Check.** `sudo quibbon check` tells whether the certificate fits.
2. **Add the phone:** `sudo quibbon add-phone my-phone`. Scan the QR code with the camera of the phone, open the page and create the passkey. The code
   works once, for ten minutes. In a team, add `--for anna`: the phone then has the role of the account `anna`, and stops working when the account is removed.
   On Windows it is `-For anna`.
3. **Install the app.** In Chrome on Android, choose "Add to home screen" in the menu. On an iPhone, "Add to Home Screen" is in the share menu, and
   alerts only work from there. Then press "Switch alerts on" in the menu of the app, and "Send a test".

A PC works in the same way: open the link in its browser, and use Windows Hello or another passkey. It gets the same app as a phone.

You sign in again once a week. An alert tells you when a phone was added, and when one signs in from the internet.

**If a phone is lost,** run `sudo quibbon remove-device my-phone`. Without your face, finger or screen lock it could not approve anything, but whoever
holds it unlocked can read the dashboard until you do.

A passkey belongs to the name in `url`. If you change the name, add your phones again. Your browser may keep the passkey in your Google or Apple
account, and so also have it on your other devices with that account. Protect that account well.

## Status pages for customers

The dashboard makes [status pages](../README.md#status-pages-for-customers), and it only answers on the server itself. Customers reach the pages in one of two ways.

**With a web server in front.** Let your web server on the same machine pass on the addresses that begin with `/status/`, and nothing else. For nginx, in the `server` block of a
website with a certificate:

```
location /status/ {
    proxy_pass http://127.0.0.1:5088;
}
```

A page then has the address `https://` + your domain + `/status/` + its id. The dashboard cannot know your domain, so put it in place of `127.0.0.1:5088` in the address that you copy.
**Never pass on `/` or `/api/`**, because that would open the sign-in of the dashboard to everyone.

**With the port of the phones.** If you [set up your phone](#on-a-server-with-a-public-address) with `"public": true`, the pages already work there, and the dashboard shows the right address.
Your customers then also learn the address of your app for phones. They cannot sign in there.

## Connect a server to a hub

The hub is the Quibbon whose dashboard shows all servers. It has `"hub": { "enabled": true }` in its settings.

**The hub calls the server.** Use this when the server has a public address, or both are in the same network. The hub needs no open port.

1. On the hub's dashboard, open "All servers" and copy the command under "Add a server".
2. Run it on the server: `sudo quibbon join-hub <id of the hub>`. With `--manage` at the end, the hub may also approve actions, and not only
   look. On Windows: `& "$env:ProgramFiles\quibbon\quibbon.ps1" join-hub <id of the hub>`, with `-Manage`.
3. Open the port on the server, TCP 5089, in its own firewall and in the one of its provider. Quibbon changes no firewall for this. If the
   hub has a fixed address, open the port for that address only. Examples:
   ```
   sudo ufw allow 5089/tcp
   New-NetFirewallRule -DisplayName quibbon -Direction Inbound -Protocol TCP -LocalPort 5089 -Action Allow
   ```
4. Paste the line that the command showed into the hub's dashboard and give the server a name. With `--manage`, the page then shows what runs on the
   server, and you tick what Quibbon should watch.

**The server calls the hub.** Use this when the server is behind a router and the hub has a public address. Set
`"hub": { "enabled": true, "acceptCalls": true }` on the hub and open TCP port 5089 there. The command then has the address of the hub in front:
`sudo quibbon join-hub hub.example.com:5089/<id of the hub>`.

**The LLM.** From then on, a server without an LLM of its own uses the one of the hub, and parts of its logs go there. The command says so. A
server whose settings name a provider keeps it, also `none`. To change that, set `llm.provider` to `hub` with `sudo quibbon edit`.

The ids are fingerprints of public keys. They are not secret, but each must arrive unchanged, so copy them over a connection you trust, such
as SSH.

**Remove a server** on the hub's dashboard, and run `sudo quibbon leave-hub` on the server. If the hub was broken into or stolen, run that on
every server.

**Keep Quibbon up to date**, above all on a server with an open port. The system updates bring fixes for the TLS library, but not for .NET,
which is part of the Quibbon package. So Quibbon asks Microsoft once a day which .NET releases have security fixes, and tells you when its own
misses some. It sends nothing about the server. To turn that off, set `"updates": { "check": false }`. A hub also tells you when a server has
had an older Quibbon than the hub for an hour.

## Update

**From a version before 0.56.0:** nothing changes on Linux. On Windows, Quibbon now sees much more, so expect some problems right after the update: security updates that wait, a needed reboot, failed services and scheduled
tasks, disks that warn, new accounts and open ports, and everything that the first [hardening test](https://github.com/quibbon/quibbon#hardening-test) finds. Put services and tasks that do not matter into `monitor.system.ignoreUnits`.
Websites and application pools of IIS and every SQL Server are watched by themselves. For SQL Server, the first message shows a few lines that an administrator of SQL Server runs once, see
[SQL Server](https://github.com/quibbon/quibbon#sql-server). To look for attacks in the logs of IIS, press "Choose logs" under "Watched".

**From a version before 0.55.0:** on Linux, the [hardening test](https://github.com/quibbon/quibbon#hardening-test) runs for the first time right after the update, and then each night at 03:30.
It can open several problems at once, about things that were so before. Approve `accept_finding` for what you want to be so. To switch the test off, set `"hardening": { "enabled": false }` in `monitor`.

**From a version before 0.54.0:** if you block clear attackers without asking, 2 different requests that only attackers send, such as `/.env` or an exploit for a router, are now enough within an hour. Put addresses that must
never be blocked, such as your own or that of a scanner you use yourself, into `harness.firewall.neverBlock`. Blocks that the security review suggested are no longer offered after 3 hours, unless the attack goes on. A website that may
have given away a secret file stays a problem until you block the attacker or ignore it.

**From a version before 0.53.0:** if a proxy or load balancer other than Cloudflare stands in front of a server with its own public address, set `"behindProxy": true` for its websites in `monitor.websites`. Otherwise Quibbon
says that they are hosted elsewhere when they are down. Rules now look first at a website that is down, and the AI only if it stays down for 5 minutes. To have the AI look at once as before, switch off
"Explain websites that are down without the AI when the cause is clear" under "Safety". Update the servers of a hub too, because each server tells the hub which websites are hosted elsewhere.

**From a version before 0.52.0:** nothing to do. Rules now explain attacks in which the attacker got nothing, so they use no tokens. To have the AI look at each of them as before,
switch off "Explain known attacks without the AI" under "Safety". Each problem says whether rules or the AI identified it. The count begins with the problems that are still in the list.

**From a version before 0.51.0:** nothing changes by itself, except on a hub whose [address for clients](#open-an-address-for-clients) is below `quibbon.com`. There, and wherever you set an approval page later,
passkeys belong to the domain above both pages. So each person of a client needs a new link once and creates the passkey again: "People", then "Lost passkey" beside the person. New are [owners](#let-clients-add-servers-and-people-themselves), a [hub only for customers](#a-hub-only-for-customers), and [backups of a hub](#back-up-a-hub-or-move-it-to-another-machine).

**From a version before 0.50.0:** nothing changes by itself. Under "Safety", administrators can now choose for each action whether it asks first, runs by itself or is switched off.
To leave that to the settings file, set `"changeOnDashboard": false` in `harness`. The switch for clear attackers is now below `block_address`.
[Clients](#give-clients-a-look-at-their-servers) are new too. If you go back to an older version, the accounts of clients do not work there.

**From a version before 0.49.1:** nothing to do, but everybody signs in once more, on the dashboard and on the phones. Signing out now ends a sign-in everywhere. When the hub looks into a problem
by itself, its AI looks only at the server that has it. The hub sends at most 30 messages an hour about one server, and then says so.

**From a version before 0.49.0:** three things can need a change:

- If a reverse proxy of your own passes the dashboard on under your domain, add the domain to the settings: `"dashboard": { "hosts": ["care.example.com"] }`. The dashboard now refuses
  names that it does not know, because a hostile website could use one. The viewer, SSH tunnels and status pages work as before.
- A listed log or settings file is not read any more through a link that another account made to a file that is not its own. `sudo quibbon check` names such a link. Put the real file into the settings.
- Telegram shows no button for an action whose description does not fit into the message. Approve it on the dashboard.

**From a version before 0.48.0:** nothing to do. `sudo quibbon set-ai` is new, see [Choose the AI](#choose-the-ai).

**From a version before 0.47.0:** nothing to do. `sudo quibbon set-claude` and `sudo quibbon set-telegram` are new. When the viewer opens a server on your hub, the
page now says that it needs the token of the hub.

**From a version before 0.46.0:** Quibbon was called Guardkeep. On Linux, the installer takes an existing Guardkeep over: settings, keys, history, accounts,
connections, phones, firewall blocks and the account of the service. Guardkeep stays until Quibbon runs, and comes back by itself if something goes wrong.
**Update the hub first:** a hub that is still called Guardkeep refuses the questions that a Quibbon server has for its LLM. This is different afterwards:

- The command is `sudo quibbon`. `sudo guardkeep` still works. The folders are `/etc/quibbon` and `/var/lib/quibbon`, and the variables in
  `/etc/quibbon/quibbon.env` begin with `QUIBBON_`.
- Sign in once more, on the dashboards and on the phone with its passkey. The phone may ask whether the app may change its name.
- When certbot copies the certificate for phones, the installer corrects its command. If another tool copies it, change the folder and the group there
  to `quibbon`. The installer names the files in which it finds the old name.
- On your PC, close the window of the old viewer, then start the new one. It copies the key and the list of your servers.
- **To go back,** run `sudo quibbon back-to-guardkeep`. It keeps the settings and everything that was recorded since. If there is a hub, go back on its servers
  first. The command first names what Guardkeep could not undo, such as containers that Quibbon updated. Guardkeep is kept for this in
  `/opt/quibbon/guardkeep`, where only root can look. Delete that folder when you do not want to go back any more.
- A server that still has mySRE, from before version 0.17.0, needs Guardkeep 0.45.0 first.
- On Windows, remove Guardkeep with its `uninstall.ps1` first. Its settings are not taken over.

**From a version before 0.45.0:** the viewer on your PC asks once per server before it opens one through its hub, because any server could say that it is the hub. When a server does
not answer, choose the hub in the list "Your servers". From now on, `sudo quibbon update` only takes signed releases. This one is not checked yet, because the installed
version has no key.

**From a version before 0.44.0:** nothing to do. From now on, `sudo quibbon update` installs the newest version.

**From a version before 0.43.0:** nothing to do. You stay signed in, and the token, your phones and Telegram work as before. "People" can now give the people of a team accounts
with roles. If you ever go back to an older version, accounts do not work there, and you sign in with the token again.

**From a version before 0.42.0:** nothing to do. The dashboard has a new design. Everything is still there; the problems of all servers now have a page of their own.

**From a version before 0.41.0:** nothing to do. "Watched" can remove from its lists what is not watched.

**From a version before 0.40.0:** nothing to do. "Watched" now lists the logs that are searched for attacks, and "Expect a job" is the new name of "Add a job".

**From a version before 0.39.0:** nothing to do. "Overview" and "All servers" now show the tokens that the AI used.

**From a version before 0.38.0:** nothing changes by itself. "Safety" has a new switch to block clear attackers without asking you.

**From a version before 0.37.0:** attacks no longer send a message each. One summary at 8:00 tells of them. To get each of them as before, switch on "Each attack right away"
under "Messages" of the server.

**From a version before 0.36.1:** start the new viewer on your PC, and update the hub. A server whose port is only open for the hub then opens on the hub's dashboard.

**From a version before 0.36.0:** nothing to do. "Problems" can now ignore open problems and clear the list of finished ones, and an alert about an attack can also block
the range of the attacker.

**From a version before 0.35.0:** look at "Watched" on each server. It now says whether Quibbon looks for attacks there, and can switch it on. A server that was set up
beside fail2ban, CrowdSec or Homunculus.Sec, or before version 0.6.0, does not look for them. An alert about an attack also has a button to block the address.

**From 0.34.0 or older:** reload the dashboard once in the browser after the update. From 0.34.1 on, an open page does that by itself.

**From a version before 0.33.0:** nothing to do. The page "All servers" can now show the servers in groups, and make status pages for customers.

**From a version before 0.32.0:** when a container could have a newer image for 7 days, Quibbon now proposes the update. It never updates one without your approval. If
something else keeps your containers up to date, set `"imageDays": 0` in `monitor.containers`.

**From a version before 0.31.0:** a summary of all servers now comes every Monday at 08:00. Switch it off, or choose another time, on the page "All servers", or with a
single server on the page "Messages". A server with an older version is named in it, but nothing more is told about it.

**From a version before 0.30.0:** nothing to do. The measurements of the last 30 days are kept from now on, and after 5 days Quibbon tells when a disk will be
full. If a week before is too early or too late for a message, set `monitor.history.diskFullDays`. Update the hub and the server for the charts.

**From a version before 0.29.0:** nothing to do. The page "Changes" shows what changed on a server before a problem. Update the hub and the server for it.

**From a version before 0.25.0:** nothing to do. Quibbon can now test whether the dump of a database can be restored. That starts only when you choose it for a
backup. Update the hub and the server for it.

**From a version before 0.22.0:** nothing to do. The page "Watched" now also covers disks, databases, certificates and backup folders. Update the hub and
the server for it. Every 15 minutes, Quibbon looks whether something new runs on the server, and asks once whether to watch it (`monitor.tellNew`).

**From a version before 0.20.0:** nothing to do. The dashboard can now also change which services, containers and websites are watched, and so can a hub
with `--manage`. If only the settings file should decide that, add `"changeOnDashboard": false` to `monitor`. Update the hub and the server for this page.

**From a version before 0.18.0:** nothing to do. A server with alerts of its own now also tells you when its hub is away. `quibbon check` says whether
addresses can be blocked in the firewall, and counts it as a problem when the settings switch blocking on but `iptables` is not installed.

**Several Linux servers from a Windows PC:** put their names, as you use them with ssh, into `update.json` next to `update.ps1` in the source
code, the hub first:

```json
{ "wsl": true, "servers": ["home-server", "web-server"], "byHand": ["windows-server"] }
```

Then `.\update.ps1` runs `sudo quibbon update` on one after the other. You only type the sudo passwords. If a
server fails, the ones after it stay as they are, and the same command goes on from there. `"wsl": false` uses the ssh of Windows. At the end it
shows which version runs on each server, and reminds you of those in `byHand`, which it cannot update.
For a build that is not published, `.\update.ps1 0.56.0 -FromThisPC` copies the package from the folder `publish` instead, or from where
`store-packages.ps1` puts it. Its signature is not checked.

**One server:**

Run `sudo quibbon update`, on Windows `& "$env:ProgramFiles\quibbon\quibbon.ps1" update`. An older Quibbon does not know that yet: run the command from the
beginning of this page again. Or copy, unpack and install the new package. The settings and data stay. If the new version does not accept the settings, nothing is changed.

**From a version before 0.7.0:** the nightly security review and the weekly cleanup are off until you add them. Run `sudo quibbon edit` and put
this above `"telegram"`:

```json
"automations": [
  { "name": "Nightly security review", "kind": "security", "at": "03:00" },
  { "name": "Weekly cleanup", "kind": "cleanup", "at": "04:00", "days": ["Sunday"] }
],
```

To see one at once, press "Run now" under "Tasks" on the dashboard.

**From a version before 0.10.0:** Quibbon now watches for new accounts, administrators, SSH keys, sudo rules and open ports. What is there at the first
start counts as known. See [New ways into the server](../README.md#new-ways-into-the-server).

**From a version before 0.9.0:** Quibbon now also reads the access logs in `diagnostics.logs` for failed requests, and tests the configuration of your
web servers. New kits are not added by themselves: `sudo quibbon kits` shows the lines for the databases on this server. A needed reboot now counts
from the first update that asked for it, so a server that waits for long is reported at once.

**From a version before 0.8.0:** on Linux, Quibbon now also watches USB disks and disks formatted with FAT or NTFS. If one of them is meant to be
full, give it a limit of its own, or `"enabled": false`, in `monitor.disks`.

Quibbon also reports more: failed services and jobs of systemd, security updates that wait, a needed reboot, certificates that run out, disks
that warn. Expect some incidents right after the update. Put units that do not matter into `monitor.system.ignoreUnits`.

The update keeps your settings, so two things are for you to add with `sudo quibbon edit`: your [backups](../README.md#backups-updates-certificates-and-applications)
in `monitor.backups`, and [kits](kits.md) for your databases.

## Build a package with the newest .NET

When Quibbon says that its .NET misses security fixes, raise `PackagedDotNet` in `src/Quibbon/Quibbon.csproj` to the version it names, and `Version`
in `Directory.Build.props`. Then build the package again. A newer .NET SDK is not needed.

## Containers

Quibbon watches Docker containers like services: `docker:shop` in `monitor.services` is the container `shop`. It reports one that is
stopped, missing, or fails its own health check, and can restart it. `docker:shop` as a path in `diagnostics.logs` is its output.

Access to Docker means full rights on the server, so only the helper has it. It can look at containers, read their output,
restart and stop those in the settings, update them to a newer image after your approval, empty their log, and run the programs that a [kit](kits.md) names for them.
