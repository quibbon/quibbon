import type { Role } from './types.ts';

/** What each role may do, from the least to the most. */
export const roles: Record<Role, { name: string; text: string; own: string }> = {
  viewer: { name: 'Viewer', text: 'Sees everything and changes nothing.', own: 'You see everything, and change nothing.' },
  operator: { name: 'Operator', text: 'Also asks the AI, approves or declines fixes, blocks attackers and starts tasks.', own: 'You see everything, ask the AI, approve or decline fixes, block attackers and start tasks.' },
  administrator: { name: 'Administrator', text: 'Also approves commands that the AI wrote, installs updates, opens the terminal, and decides what is watched and who gets in.', own: 'You may do everything, also decide who gets in.' },
};
/** The code in the address of an invitation, or nothing. The browser does not send this part of the address. */
export const codeIn = (hash: string) => /^#join\/([0-9a-f]{32})$/.exec(hash)?.[1] ?? '';
/** The same for the code of another device. */
export const deviceCodeIn = (hash: string) => /^#device\/([0-9a-f]{32})$/.exec(hash)?.[1] ?? '';
