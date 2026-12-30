// Fixed here, because nothing that comes with a link may change them.
export const settings = {
  /** For which the passkeys are made. */
  domain: 'quibbon.com',
  /** The only address that gets the answer. */
  app: 'https://app.quibbon.com',
  /** The hub for customers with its address, as HOST:PORT/ID, which the command for their servers names. Empty until there is one: then the page only shows the line of the passkey. */
  hub: '',
  /** Where a server gets Quibbon from, if it does not have it yet. */
  installer: 'https://github.com/quibbon/quibbon/releases/latest/download/get.sh',
};
