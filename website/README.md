# The website of Quibbon

It now says **"coming soon"**: the program can be used today, and the version that we host is not open yet. The page gets the reader to write to us. The reader is a developer, freelancer or agency with a few servers and no wish to run a hub.
It will be at https://quibbon.com, and customers will sign in at https://app.quibbon.com.

The texts for the opening of the hosted version are in commit d3249b5: `git show d3249b5:website/index.html`.

These are plain files: no build, no scripts, no cookies, nothing from other sites. To change a text, edit `index.html`.

## Look at it

Open `index.html` in a browser, or serve the folder, for example with `python -m http.server 8000 --bind 127.0.0.1 --directory website`, and open http://127.0.0.1:8000.
It follows the light or dark setting of the computer.

## Make the pictures again

`node website/pictures.js` takes them from the [demo](../docs/demo/serve.js), with invented servers, and writes them into `img`. It needs Playwright (`npm install -g playwright`).
Do this when the dashboard looks different. If a picture gets another size, change `width` and `height` in `index.html` too.

The page says "full in about 9 days" about the disk. That is what the demo shows for it. The colours in `style.css` come from `src/Quibbon.Web/src/app.css`.

## Before the "coming soon" page goes online

- [ ] `legal.html`: `[name]`, `[address]`, `[tax number]`, and what else the law asks for.
- [ ] `privacy.html`: `[e-mail provider]`, how long messages are kept, `[name]`, `[address]`, and the legal basis,
      rights and authority for complaints.
- [ ] Somebody who knows the law has read both pages. They contain only facts, and no legal text.
- [ ] The mailbox `quibbon@it-tudes.tech` exists and receives mail, and somebody answers. The address is in all three pages, also in the buttons.
- [ ] The planned prices and "without tax" are confirmed.
- [ ] https://github.com/quibbon/quibbon is public, and the installation from there works, because the page says that the program is available now.
- [ ] DNS: quibbon.com and www.quibbon.com point to the server.
- [ ] The certificate for both names is there and renews by itself.
- [ ] `README.md` and `pictures.js` are not uploaded. The pages do not need them.

## Before the hosted version opens

On 2026-12-29 these points were open:

- [ ] The texts of commit d3249b5 are back, with what changed since.
- [ ] Customers can approve and decline fixes on the hosted hub. In 0.49.0 the people of a client can only look.
- [ ] The sign-in for customers is released and tried on real computers and phones.
- [ ] Customers get alerts of their own. In 0.49.0 alerts go to the team of the hub only. The page does not mention alerts for them, and the answer about a hub that is down does not either:
      while it is away, only a server with its own Telegram bot, e-mail or webhook can send any.
- [ ] A security test shows that no customer reaches the servers of another.
- [ ] The hosted hub accepts calls from servers (`acceptCalls`), as the page says.
- [ ] We really update and back up the hub.
- [ ] The AI that we can add is chosen, with its price and monthly limit, and the agreement with a customer names it.
- [ ] Customers without this option cannot use the AI of the hosted hub. In 0.49.0 every connected server without an AI of its own uses it by default. A server can refuse that
      (`llm.provider` is `none`), but the hub cannot decide it for one customer or server.
- [ ] AI use can be limited for each customer and month. In 0.49.0 there is only `hub.maxAnswersPerHour`: one number that counts for every server.
- [ ] The number of servers of a customer can be limited to the plan: 10 for Pro, 50 for Ultra.
- [ ] There is a way to pay and to send invoices.
- [ ] The prices and the words "Prices without tax" are confirmed, also for customers who are not companies.
- [ ] The version that customers get is published at https://github.com/quibbon/quibbon.
- [ ] The limits under "Your server has the last word" still fit the code (`Server.CallAsync`, `Harness.Choose`, `FleetLink.HandleAsync`).
- [ ] A link "Sign in" to https://app.quibbon.com is in the navigation, as soon as something answers there.

The font is Inter, under the SIL Open Font License in `fonts/inter-OFL.txt`. Keep that file beside it.
