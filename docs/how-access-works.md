# How signing in, security and approving work

This page explains, with pictures and one example from beginning to end, who can do what in Quibbon and why the server believes them. It describes version 0.51.0.
All names, addresses, ids and codes are invented. [design.md](design.md) has the exact rules.

1. [The idea in one minute](#1-the-idea-in-one-minute)
2. [The map: all parts](#2-the-map-all-parts)
3. [Signing in: who are you?](#3-signing-in-who-are-you)
4. [Rights: what may you do?](#4-rights-what-may-you-do)
5. [Approving on your own servers](#5-approving-on-your-own-servers)
6. [Approving on a customer's server](#6-approving-on-a-customers-server)
7. [How a customer's server learns whom to trust](#7-how-a-customers-server-learns-whom-to-trust)
8. [What if somebody breaks in?](#8-what-if-somebody-breaks-in)
9. [Short answers and words](#9-short-answers-and-words)

## 1. The idea in one minute

Before anything changes on a server, three questions need a "yes". Each one has its own part of Quibbon.

```mermaid
flowchart LR
    A["<b>1. Who are you?</b><br/>Signing in<br/><i>passkey or password</i>"] --> B["<b>2. May you do this?</b><br/>Rights<br/><i>role, and list of people</i>"]
    B --> C["<b>3. Do you want exactly this?</b><br/>Approving<br/><i>you see the text, then say yes</i>"]
    C --> D["<b>The server does it</b><br/><i>only if it is on its<br/>list of allowed actions</i>"]
```

One more rule stands behind all three: **the server has the last word.** Whatever a web page, a hub or an AI says, the server itself checks the request against its own settings.

## 2. The map: all parts

There are two separate worlds. They run the same program, but they differ in whom the server trusts.

| | Your own servers | Servers of hosted customers |
|---|---|---|
| Who decides | your team | the customer, and nobody else |
| Whom the server trusts | the hub of your team | only the passkeys on the customer's signed list |
| The hub is | a control room | a postman, which carries messages and cannot approve |
| Setting on the server | `fleet.access`: `view` or `manage` | `fleet.access`: `owner` |

### World A: your own servers

```mermaid
flowchart LR
    PC["<b>PC of your team</b><br/>viewer or SSH tunnel"]
    PH["<b>Phone of your team</b><br/>app"]
    CL["<b>People of a client</b><br/>browser"]

    subgraph HUB["Hub of your team"]
        D["Dashboard"]
        P["App for phones"]
        E["Address for clients"]
    end

    S1["<b>shop1</b><br/>access: manage"]
    S2["<b>mail1</b><br/>access: view"]

    PC -->|"password or token"| D
    PH -->|"passkey"| P
    CL -->|"passkey"| E
    HUB -->|"look and approve"| S1
    HUB -->|"look only"| S2
```

### World B: servers of hosted customers

```mermaid
flowchart LR
    A["<b>Anna</b><br/>owner at the customer<br/>Bella Pizza"]

    H["<b>Hub only for customers</b><br/>my.example.com<br/><i>shows and carries</i>"]
    G["<b>Approval page</b><br/>approve.example.com<br/><i>shows the text, asks for the passkey</i>"]

    subgraph S["Anna's server web1"]
        Q["<b>Service</b><br/>no rights<br/><i>talks to the network</i>"]
        R["<b>Helper</b><br/>root<br/><i>checks the signature, acts</i>"]
        Q -->|"local only"| R
    end

    A -->|"1. sign in, press Approve"| H
    A -->|"2. read and sign"| G
    Q <-->|"port 5089, opened by web1"| H
    H x-.-x|"no connection"| G
```

The two pages never talk to each other. Only Anna's browser goes from one to the other. The approval page belongs on a machine that the hub cannot reach, so breaking into one does not give the other.

### What each part does

| Part | Its job | What it cannot do |
|---|---|---|
| **Hub of your team** | shows all your servers, passes on what your team approved | act on a server that says `view` |
| **Hub only for customers** | sign-in, pages, alerts, carries requests and signatures | approve anything, or add a passkey to a server's list |
| **Approval page** | shows the exact text and has the passkey sign it. Four fixed files | reach any server or hub, or act by itself |
| **Service** on each server (`quibbon`) | measures, finds problems, asks the AI, talks to the hub | change the server directly: it has an account without rights |
| **Helper** on each server (`quibbon-helper`) | checks owners' signatures, runs allowed actions, writes the audit log | be reached over the network, or run an action the settings do not allow |
| **Harness**, inside the helper | the closed list of allowed actions, such as "restart nginx" | do anything that is not on the list |
| **AI** | explains a problem and suggests an action from the list | run anything itself |
| **Passkey** on a phone or PC | proves that a person is there and agrees | be typed, guessed, or used on a false copy of the page |

## 3. Signing in: who are you?

### How a passkey works

A passkey is a pair of keys. Think of a **stamp** and a **picture of its print**. The stamp stays on Anna's device, or in her password manager. Everybody may know the print.

```mermaid
sequenceDiagram
    autonumber
    actor Anna
    participant Phone as Anna's phone
    participant Hub as my.example.com
    Note over Phone,Hub: Once: create the passkey
    Phone->>Phone: makes a private key and a public key
    Phone->>Hub: only the public key
    Note over Phone,Hub: Each time: sign in
    Hub->>Phone: a new random question, "7Kq2..."
    Phone->>Anna: Is it you?
    Anna->>Phone: finger, face or screen lock
    Phone->>Hub: the question, signed with the private key
    Hub->>Hub: fits the public key? Then it is Anna
```

- **Nothing secret is sent.** Somebody who steals the list of public keys from the hub can sign in nowhere with it.
- **An old answer is worth nothing,** because the question is new each time.
- **A false page gets nothing.** The browser only uses the passkey on the domain that it was made for.

### Every way in

| Who | Way in | What they prove | How long it lasts |
|---|---|---|---|
| Your team, PC | dashboard, through the viewer or an SSH tunnel | the PC proves its key, or SSH does. Then name and password, or the token of the dashboard | 7 days, longer while it is used |
| Your team, phone | app for phones | passkey. An administrator added the phone with a QR code | 7 days |
| Your team, Telegram | the one chat in the settings | it is this chat | no sign-in |
| People of a client or customer | address for clients | passkey. The first one is made with an invitation link, good once and for 3 days | 1 day |

After five wrong passwords, an account has to wait. The token always works, so nobody is locked out. That is why it must be kept like a root password.

### Machines prove who they are too

A server and its hub also have a key each. The fingerprint of the public key is the machine's **id**. Each side knows the id of the other and accepts no one else.

```mermaid
sequenceDiagram
    participant S as web1 (id ab543eb9...)
    participant H as Hub (id c29c469c...)
    participant X as A stranger (id 77aa01fe...)
    S->>H: call, and prove the key of ab543eb9...
    H->>S: prove the key of c29c469c...
    Note over S,H: Both ids are the expected ones: connected and encrypted
    X->>H: call, and prove the key of 77aa01fe...
    H--xX: unknown id, the connection ends
```

**Example:** somebody makes `my.example.com` lead to their own machine. `web1` calls it, but that machine cannot prove the key of `c29c469c...`, so `web1` hangs up and sends no data.

## 4. Rights: what may you do?

Signing in only says who you are. The role says what you may do.

**In your team:**

| Example | Role | May |
|---|---|---|
| Lena | Viewer | see everything, change nothing |
| Tom | Operator | also ask the AI, approve or decline fixes, block addresses |
| Ada | Administrator | also manage people, choose what is watched and what runs without asking, approve commands that the AI wrote |

**At a hosted customer:**

| Example | Role | May |
|---|---|---|
| Carl | Can look | see everything of Bella Pizza, change nothing |
| Ben | Can approve | also ask the AI, and approve or decline fixes with the passkey |
| Anna | Owner | also add servers and people, choose what is watched and what runs without asking |

**The people of a client on your team's hub** can only look. You can let some of them approve three small fixes there: start, restart or reload one service. Everything else stays with your team.

### Who checks the role?

This is the most important difference between the two worlds:

**World A: your own servers**

```mermaid
flowchart LR
    A1["The <b>hub</b> checks:<br/>Tom is an operator"] --> A2["The <b>server</b> checks:<br/>may this hub act here?"] --> A3["The <b>harness</b> checks:<br/>is the action allowed?"]
```

**World B: hosted customers**

```mermaid
flowchart LR
    B1["The <b>hub</b> checks:<br/>Ben can approve<br/><i>only saves useless trips</i>"] --> B2["The <b>server</b> checks:<br/>Ben's signature, and<br/>what Ben may sign"] --> B3["The <b>harness</b> checks:<br/>is the action allowed?"]
```

In world A, the server believes its hub about who Tom is. In world B, the server believes nobody and checks the person itself.

## 5. Approving on your own servers

**Example:** nginx stops on `shop1`. Tom is an operator, and `shop1` lets the hub act (`manage`).

```mermaid
sequenceDiagram
    autonumber
    participant S as shop1
    participant AI
    participant H as Hub of your team
    actor Tom
    S->>S: the rule finds: nginx is stopped
    S->>AI: what is wrong? (state and log lines)
    AI->>S: suggestion: restart_service, nginx
    S->>S: harness: is it on the list? Yes
    S->>H: a fix waits for approval
    H->>Tom: alert: "shop1: nginx is stopped"
    Tom->>H: Approve
    H->>H: signed in? An operator? Yes
    H->>S: approve, by Tom
    S->>S: is the hub allowed to act? Would it still do the same?
    S->>S: restart nginx, measure again, write the audit log
    S->>H: nginx was restarted and is running
```

**What "Approve" needs depends on where Tom is:**

| Where | What Tom does |
|---|---|
| Dashboard on the PC | presses "Approve". The sign-in and the role count |
| Phone | presses "Approve" **and** uses the passkey, each time. A phone that lies around unlocked is not enough |
| Telegram | presses the button in the chat. The chat and its account count |

**Each action has a mode,** which decides whether a person is asked at all:

| Mode | Example | What happens |
|---|---|---|
| `ask`, the default | restart nginx | waits until somebody approves it |
| `auto` | delete old log files | runs by itself, by default at most 3 such actions in an hour |
| `off` | reboot the server | does not exist, also not for the AI |

A new installation is in **dry run**: it shows what it would do, and changes nothing.

## 6. Approving on a customer's server

This is the same problem on `web1`, a server of the customer Bella Pizza. Anna is its owner. Here a click is not enough: Anna's passkey must sign the exact text, and `web1` checks it.

### The whole way

```mermaid
sequenceDiagram
    autonumber
    actor Anna
    participant H as Hub<br/>my.example.com
    participant G as Approval page<br/>approve.example.com
    participant S as web1
    S->>H: nginx is stopped, a fix waits for approval
    H->>Anna: alert
    Anna->>H: sign in with the passkey, press Approve
    H->>S: approve this?
    S->>H: not without a signature. This is what I would do
    Note over H,S: The answer has the text and a number<br/>that is good once, for 2 minutes
    H->>Anna: go to the approval page, with that answer
    Anna->>G: opens it
    G->>Anna: shows the server and the text
    Anna->>G: reads it, and signs with the passkey
    G->>Anna: back to the hub, with the signature
    Anna->>H: here is the signature
    H->>S: approve this, signed
    S->>S: checks the signature itself
    S->>S: restarts nginx, writes the audit log
    S->>H: nginx was restarted and is running
    H->>Anna: Done
```

Anna uses the passkey **twice for two different things**: once to sign in and see the page, and once to sign this one action.

### The sample data, step by step

**Step 5: what `web1` answers.** The text comes from the server, not from the hub:

```json
{
  "server":  "ab543eb9...",
  "machine": "web1",
  "number":  "0RzfiJCq...",
  "subject": "Approve:3aa14019...",
  "choice":  "approve",
  "text":    "Restart the service nginx, or start it if it is stopped.\n\nAction: restart_service\nservice: nginx",
  "keys":    ["AkeN4c...", "9tKO7b..."]
}
```

| Field | Meaning |
|---|---|
| `server`, `machine` | which server it is for |
| `number` | made by `web1`, good once and for 2 minutes |
| `subject` | the kind of request, and a fingerprint of all of it |
| `text` | exactly what will be done. Anna reads this |
| `keys` | the passkeys that may sign it: Anna's and Ben's |

**Step 8: what Anna sees** on the approval page:

```text
Approve this?
On the server web1 (ab543eb9...)

  1  Restart the service nginx, or start it if it is stopped.
  2
  3  Action: restart_service
  4  service: nginx

[ Approve with your passkey ]   [ Go back ]
```

**Step 9: what is signed.** The page turns everything above into one fingerprint, and the passkey signs that. If a single letter changes, the fingerprint is another one:

| What changed | Fingerprint begins with |
|---|---|
| nothing, this is the real one | `94aa07b2b7147534` |
| `nginx` became `mysql` | `31441984e6abb4c2` |
| `web1` became `web2` | `f45065f25da437a9` |
| "approve" became "decline" | `5dc8678a1a34f6a8` |

**Step 13: what `web1` checks.** It does not take the text from the hub. It writes the text again from what it knows itself, makes the fingerprint, and compares:

```mermaid
flowchart LR
    I["A signed<br/>request arrives"] --> C["<b>All 7 checks</b><br/>in the table below"]
    C -->|"all yes"| OK["<b>Do it</b>"]
    C -->|"a single no"| NO["<b>Do nothing</b><br/>and say why"]
```

| | `web1` asks itself | In the example |
|---|---|---|
| 1 | Is the number from me, and not older than 2 minutes? | `0RzfiJCq...`, 20 seconds old |
| 2 | Do I know this passkey, and may it sign this? | `AkeN4c...` is Anna, an owner |
| 3 | Was it signed on the one approval page? | `https://approve.example.com` |
| 4 | Is the fingerprint the one of what I would do? | `94aa07b2b7147534` both times |
| 5 | Did the device check the person, and is the signature right? | Anna's finger, and it fits her public key |
| 6 | Is the number still unused? | yes, the first time |
| 7 | Harness: is the action allowed, and would it still do the same? | nginx is on the list |

**Step 14: what stays in the audit log** of `web1`, which only root can read (shortened):

```json
{"kind":"owner_signed","data":{"owner":"anna","key":"AkeN4c...","Machine":"web1","Choice":"approve","Text":"Restart the service nginx, ..."}}
{"kind":"action_started","data":{"name":"restart_service","arguments":{"service":"nginx"},"approvedBy":"anna, with a passkey"}}
{"kind":"action_finished","data":{"name":"restart_service","approvedBy":"anna, with a passkey","Succeeded":true,"Message":"nginx was restarted and is running."}}
```

### What happens when somebody cheats

| Attempt | Why it fails |
|---|---|
| The hub shows Anna "restart nginx", but sends `web1` "stop mysql" with her signature | the fingerprint does not fit |
| The hub sends "approved by anna" without a signature | `web1` answers again that it needs one |
| Somebody copies Anna's signature and sends it again tomorrow | the number was used, and is too old |
| Eve signs with a passkey of her own | `web1` does not know it |
| Somebody builds a page that looks like the approval page | the address of the page is part of what is signed, and `web1` accepts only one |
| Ben, who can only approve fixes, signs "reboot without asking from now on" | his passkey counts for fixes only |

### What needs a signature?

| Kind | Examples |
|---|---|
| **No signature** | look at the server, ask the AI, leave a note, hide a problem that is over |
| **Signature of Ben or Anna** | approve or decline a fix, ignore a problem, block or unblock an address, take a change back |
| **Signature of Anna, an owner** | choose what is watched, let an action run without asking, change automations |
| **Never through the hub** | any command that the AI wrote. That works only on the server's own dashboard or in its own Telegram chat |

An action that Anna set to `auto` runs without a signature, because she signed that setting, or root wrote it into the settings file.

## 7. How a customer's server learns whom to trust

`web1` needs to know that `AkeN4c...` is Anna's passkey. If the hub simply told it, a hub that was broken into could name a passkey of its own. So the first name comes from **Anna, as root on her own server**, and each later one from **a list that an owner signed**.

### Adding the server

```mermaid
sequenceDiagram
    autonumber
    actor Anna
    participant H as Hub
    participant G as Approval page
    participant S as web1
    Anna->>H: Add a server, "web1"
    H->>Anna: go to the approval page, with a one-time code
    Anna->>G: signs the list of people
    G->>Anna: shows one command, with Anna's public key in it
    Anna->>S: runs the command with sudo
    S->>S: writes down as root: this hub, and Anna as owner
    S->>H: here I am, with the one-time code
    S->>H: connects on port 5089, both prove their keys
    Anna->>H: I ran it (this brings the signed list)
    H->>S: passes on the list that Anna signed
    S->>S: signed by Anna, whom I know: the list counts
```

The command looks like this, in one line. It works once, and for an hour:

```text
curl -fsSL https://.../get.sh | sudo sh -s -- --hub my.example.com:5089/c29c469c...
     --owner 'anna=AkeN4c....4hH7Rs...' --list 1 --act --link 'https://my.example.com/#server/CODE'
```

| Part | Says to the server |
|---|---|
| `--hub` | call this hub, and accept only this id |
| `--owner` | trust Anna's passkey |
| `--list 1` | take no list of people that is older than number 1 |
| `--act` | really do what is approved. Without it: dry run |
| `--link` | the one-time code, which puts `web1` on Anna's page |

### Adding a person

Ben is to approve fixes too. Anna signs a new list, and **one signature is good for all her servers**:

```text
List 2 of Bella Pizza
owner    anna  AkeN4c....4hH7Rs...
approver ben   9tKO7b....Y3mB9_...
```

```mermaid
flowchart LR
    B["Ben makes a passkey<br/>with Anna's link"] --> C["Ben reads Anna the code:<br/><b>g2ya xk3n ayx2 36f9</b>"]
    C --> D{"Does the approval page<br/>show Anna the same code?"}
    D -->|yes| E["Anna signs list 2"]
    D -->|no| X["Somebody put in another<br/>passkey. Do not sign"]
    E --> F["The hub carries list 2<br/>to all of Anna's servers"]
    F --> G["Each server checks:<br/>signed by an owner I know?<br/>Newer than list 1?"]
```

- **Why the code?** The hub tells Anna which passkey is Ben's. The phone call checks that it told the truth.
- **Why the number of the list?** When Anna removes Ben with list 3, nobody can bring him back by sending list 2 again.
- **A server that is switched off** gets the new list when it is back.
- **If Anna loses her only passkey,** she needs a new link and has to run the command again on each server. So have a second passkey, or a second owner.

### What the team that runs the hub can do

It sees the server's name, its customer, whether it is connected, and its version. An owner can let the team look for 1, 7 or 30 days. The team can never approve or change something on the server.

## 8. What if somebody breaks in?

```mermaid
flowchart TB
    T["Somebody took over..."] --> H1["<b>the hub of your team</b>"]
    T --> H2["<b>the hub for customers</b>"]
    T --> H3["<b>the approval page</b>"]
    T --> H4["<b>Anna's unlocked phone</b>"]
    H1 --> R1["Can run the allowed actions and change what is watched, with <i>manage</i>.<br/>Can only look at those with <i>view</i>"]
    H2 --> R2["Can see what the servers show, show false things, hold messages back.<br/><b>Cannot sign for Anna</b>"]
    H3 --> R3["Can show Anna a false text, or a false command for a new server. It reaches no server itself, so a false signature also needs the hub"]
    H4 --> R4["Can look while the sign-in lasts.<br/>Cannot approve without finger, face or screen lock"]
```

So for a server that is already connected, a false approval takes **two** machines, the hub and the approval page, and a person who signs. The command for a new server
is the one thing where the approval page alone counts, so take it only from there.

**The limits, plainly:**

- **The server itself is the ground.** Whoever is root on `web1` can do everything there. Whoever takes over its service, the part without rights, can still start the *allowed* actions, because the
  helper checks the action again but not each approval.
- **The AI may come from the hub.** False answers of a hub that was taken over could start actions that are set to `auto`, by default at most 3 in an hour. With `ask`, a person still decides.
- **Reading counts.** The passkey proves that Anna agreed to the text. It cannot know whether she read it.
- **The token of a dashboard** opens everything on that dashboard. Only root and the service can read it.

## 9. Short answers and words

**Does the approval page run the action?** No. It only makes a signature. The server acts.

**Why is there a second page?** If the hub showed the text *and* asked for the passkey, a hub that was broken into could show one thing and have another one signed.

**Can the AI approve something?** No. It can only suggest. What runs without a person is what somebody set to `auto`.

**What if the hub is off?** The server goes on watching itself. Nothing can be approved through the hub until it is back.

| Word | Meaning |
|---|---|
| **Hub** | the Quibbon that is connected with other servers and shows them |
| **Passkey** | a key on your device that replaces the password |
| **Signature** | the proof that a passkey agreed to one exact text |
| **Fingerprint**, or hash | a short number made from a text. Another text gives another number |
| **Harness** | the closed list of actions that are allowed on a server |
| **Owner, approver** | whose passkey counts on a customer's server: for everything, or for fixes only |
| **Dry run** | everything is checked and shown, and nothing is changed |
| **Audit log** | the file on each server with what was done, and who approved it |

**Where it is in the code:**

| Question | Look at |
|---|---|
| Signing in | `src/Quibbon/Accounts/`, `src/Quibbon/Entrances/`, `src/Quibbon/Phones/` |
| Roles | `src/Quibbon/Accounts/Role.cs`, `ClientOrders.cs` |
| Keys of hub and servers | `src/Quibbon/Fleet/Identity.cs`, `Link.cs` |
| What needs a signature | `src/Quibbon/Fleet/OwnerRequests.cs`, `FleetLink.cs` |
| Checking a signature, list of people | `src/Quibbon.Core/Owners/` |
| Approval page | `approve/` |
| Allowed actions | `src/Quibbon.Core/Actions/Harness.cs` |
| Service and helper | `src/Quibbon.Core/Helper/` |
