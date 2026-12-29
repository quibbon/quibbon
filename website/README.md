# The website of Quibbon

It now says **"coming soon"**: the program can be used today, and the version that we host is not open yet. The page gets the reader to write to us. The reader is a developer, freelancer or agency with a few servers and no wish to run a hub.
It will be at https://quibbon.com, and customers will sign in at https://app.quibbon.com.

The texts for the opening of the hosted version are in commit d3249b5, with the old prices: `git show d3249b5:website/index.html`.

These are plain files: no build, no scripts, no cookies, nothing from other sites. To change a text, edit `index.html`.

## Look at it

Open `index.html` in a browser, or serve the folder, for example with `python -m http.server 8000 --bind 127.0.0.1 --directory website`, and open http://127.0.0.1:8000.
It follows the light or dark setting of the computer.

## Make the pictures again

`node website/pictures.js` takes them from the [demo](../docs/demo/serve.js), with invented servers, and writes them into `img`. It needs Playwright (`npm install -g playwright`).
Do this when the dashboard looks different. If a picture gets another size, change `width` and `height` in `index.html` too.

The choice of the currency works without a script, with two radio buttons and `:has()` in `style.css`. Every price is in `index.html` twice, with the classes `eur` and `usd`.

The page says "full in about 9 days" about the disk. That is what the demo shows for it. The colours in `style.css` come from `src/Quibbon.Web/src/app.css`.

## Still open for the "coming soon" page

It is online since 2026-12-29.

- [ ] `privacy.html`: the provider of the mailbox behind ImprovMX is not named. Ale confirmed the text about how long messages are kept.
- [ ] Somebody who knows the law has read both pages. The privacy page names the legal basis and the rights, written without a lawyer.
- [x] The mailbox `quibbon@it-tudes.tech` receives mail: a test message arrived on 2026-12-29. The address is in all three pages, also in the buttons.
- [x] Ale chose the planned prices on 2026-12-29: Starter 6.99 for 3 servers, Pro 14.99 for 10, Ultra 39.99 for 25, in euros and without tax. In US dollars 7.99, 16.99 and 44.99. Look at these again if the rate moves by more than 10% (1 euro was 1.0677 dollars on 2026-12-28). A year costs ten months. 30 days to try, and some AI use is included.
- [x] https://github.com/quibbon/quibbon is public, with a release to install, because the page says that the program is available now.
- [x] DNS: quibbon.com and www.quibbon.com point to the server.
- [x] The certificate for both names is there and renews by itself. The test renewal passed on 2026-12-29.

## Put it on a server

`deploy/deploy.sh` copies the pages and the files for nginx, as root through SSH. It leaves out this file, `pictures.js` and `deploy`, and refuses while a page has a marked gap. On Windows, run it
in WSL. The server needs nginx 1.25.1 or newer and certbot.

Once, on a new server:

1. Install `libnginx-mod-stream`, and add the block of `deploy/nginx/names.example` at the end of `/etc/nginx/nginx.conf`. No other website there may listen on 443 any more.
2. `website/deploy/deploy.sh root@SERVER --nginx`
3. On the server, remove the default page and answer port 80:
   ```
   rm /etc/nginx/sites-enabled/default
   ln -s ../sites-available/quibbon-http /etc/nginx/sites-enabled/
   nginx -t && systemctl reload nginx
   ```
4. If certbot renews another certificate there with `--standalone`, port 80 is now taken, and that renewal would fail. Give its name a file like `deploy/nginx/acme-only.example`, then:
   ```
   certbot reconfigure --cert-name care.example.com --webroot -w /var/www/acme
   certbot renew --dry-run
   ```

To go online, when the list above is done and both names point to the server:

1. The certificate. For the first one, certbot asks for an e-mail address and to accept the terms of Let's Encrypt:
   ```
   certbot certonly --webroot -w /var/www/acme -d quibbon.com -d www.quibbon.com --deploy-hook 'systemctl reload nginx'
   ```
2. The pages: `website/deploy/deploy.sh root@SERVER`
3. On the server:
   ```
   ln -s ../sites-available/quibbon.com /etc/nginx/sites-enabled/
   nginx -t && systemctl reload nginx
   certbot renew --dry-run
   ```
4. From another computer: `curl -I https://quibbon.com` gives 200, `http://quibbon.com` and `https://www.quibbon.com` lead there, and the pages open on a phone without Wi-Fi.

Later changes need only step 2. `deploy.sh root@SERVER --back` returns to the version before.

`--back` changes only which version of the pages counts. It does not touch the files of nginx.

**Port 443 is sorted by name,** since 2026-12-29, so that the website and the sign-in at app.quibbon.com can share it. nginx looks at the name (`stream` with `ssl_preread`) and passes the connection on with the
PROXY protocol: app.quibbon.com to Quibbon on 127.0.0.1:5444, everything else to the website on 127.0.0.1:8443. That way both see the address of the visitor, and it is right in the log.
"Share port 443 with websites" in [docs/install.md](../docs/install.md) has the steps for Quibbon. The sign-in is a trial, so the website does not link to it.

- `deploy.sh` does not write `/etc/nginx/nginx.conf`. The block in it is in `deploy/nginx/names.example`. If you change one, change the other.
- `--nginx` remembers on the server, in `/var/lib/quibbon-website/nginx`, what it installed. If a file there is different from that and from the repository, somebody changed it. Then the script shows the
  difference and changes nothing. Take the change over into `deploy/nginx` first.
- The website needs the block, also on a server without the sign-in, because it listens only on 127.0.0.1.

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
- [ ] A customer can enter one AI key for all their servers.
- [ ] A plan can be tried for 30 days without a card, and it is decided what happens when they end.
- [ ] The AI that we include and add is chosen, with its price and monthly limit, and the agreement with a customer names it.
- [ ] Customers cannot use more AI of the hosted hub than their plan and what they added. In 0.49.0 every connected server without an AI of its own uses it by default. A server can refuse that
      (`llm.provider` is `none`), but the hub cannot decide it for one customer or server.
- [ ] AI use can be limited for each customer and month. In 0.49.0 there is only `hub.maxAnswersPerHour`: one number that counts for every server. Planned are 7 million counted tokens for Starter, 20 for Pro,
      50 for Ultra and 7 for the 30 days to try, with a warning at 80% and a stop at 100%. Counted: input + 5 x output, and input from the cache x 0.1, after the prices of Claude Haiku 5.5. Look at the
      amounts again if the model changes, or when the use of real customers is known.
- [ ] Customers see how many percent of their AI use are used, and can buy more.
- [ ] The number of servers of a customer can be limited to the plan: 3 for Starter, 10 for Pro, 25 for Ultra.
- [ ] There is a way to pay by the month and by the year, in euros and US dollars, and to send invoices.
- [ ] The prices and the words "Prices without tax" are confirmed, also for customers who are not companies.
- [ ] The version that customers get is published at https://github.com/quibbon/quibbon.
- [ ] The limits under "Your server has the last word" still fit the code (`Server.CallAsync`, `Harness.Choose`, `FleetLink.HandleAsync`).
- [ ] A link "Sign in" to https://app.quibbon.com is in the navigation. A trial answers there since 2026-12-29, but not for customers.

The font is Inter, under the SIL Open Font License in `fonts/inter-OFL.txt`. Keep that file beside it. It is the version with the axis for large sizes, from `@fontsource-variable/inter`.
The icons are those of the dashboard, from `src/Quibbon.Web/src/parts/Icon.svelte`.

The story under "How it works" is one list. On a wide screen its pictures lie on each other and appear while the steps scroll by, with scroll-driven CSS and no script. Where a browser does not know that, on small screens and with reduced motion, each step has its picture beside or below it.
