// The guide for the people of clients is written once, in docs/for-clients.md. The build makes a page of it that needs no script.
const plain = (text: string) => text.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replace(/\*\*(.+?)\*\*/g, '<b>$1</b>');

/** Knows headings, paragraphs, lists and bold words. For anything else the build stops, so that nobody reads it as it was typed. */
export function guidePage(markdown: string) {
  if (/[`[\]]|^#{3}|^[ \t]+\S|^\|/m.test(markdown)) throw new Error('The guide for clients has only headings, paragraphs, lists and bold words.');
  const parts = markdown.replaceAll('\r', '').trim().split(/\n{2,}/).map(part => {
    const lines = part.split('\n'), heading = /^(##?) (.+)$/.exec(part);
    if (heading) return `<h${heading[1]!.length}>${plain(heading[2]!)}</h${heading[1]!.length}>`;
    for (const [tag, sign] of [['ul', /^- /], ['ol', /^\d+\. /]] as const)
      if (lines.every(l => sign.test(l))) return `<${tag}>${lines.map(l => `<li>${plain(l.replace(sign, ''))}</li>`).join('')}</${tag}>`;
    return `<p>${plain(lines.join(' '))}</p>`;
  });
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<title>How to use this page · {product}</title>
<link rel="icon" href="/icon.svg">
<link rel="stylesheet" href="/app.css">
</head>
<body class="guide">
<main>
<p class="brand"><img src="/icon.svg" alt="" width="32" height="32">{product}</p>
${parts.join('\n')}
<p><a href="/">Go to the page</a></p>
</main>
</body>
</html>
`;
}
