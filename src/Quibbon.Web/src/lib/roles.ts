import type { Role } from './types.ts';

/** What each role may do, from the least to the most. */
export const roles: Record<Role, { name: string; text: string; own: string }> = {
  viewer: { name: 'Viewer', text: 'Sees everything and changes nothing.', own: 'You see everything, and change nothing.' },
  operator: { name: 'Operator', text: 'Also asks the AI, approves or declines fixes, blocks attackers and starts tasks.', own: 'You see everything, ask the AI, approve or decline fixes, block attackers and start tasks.' },
  administrator: { name: 'Administrator', text: 'Also approves commands that the AI wrote, installs updates, opens the terminal, and decides what is watched and who gets in.', own: 'You may do everything, also decide who gets in.' },
};
/** What somebody of a client may do. The first is for everybody. */
export type ClientRole = 'look' | 'approve' | 'owner';
export const clientRoles: Record<ClientRole, { name: string; text: string }> = {
  look: { name: 'Can look', text: 'Sees the servers, their problems and what happened, and changes nothing.' },
  approve: { name: 'Can approve', text: 'Also approves or declines fixes, each time with their passkey. Where your team looks after a server, only to start, restart or reload one service. Where the client owns it, every fix that the server offers, and asking the AI.' },
  owner: { name: 'Owner', text: 'Also adds and removes people and servers of the client. On servers that the client owns, also chooses what runs without asking and what is watched. Such a server has its own list of whose passkey counts, so this alone gives nobody power over it.' },
};
/** The same for an owner, about their own people. */
export const ownRoles: Record<ClientRole, { name: string; text: string }> = {
  look: { name: 'Can look', text: 'Sees the servers, their problems and what happened, and changes nothing.' },
  approve: { name: 'Can approve', text: 'Also asks the AI, approves or declines fixes, blocks attackers and takes changes back, each time with their passkey.' },
  owner: { name: 'Owner', text: 'Decides everything, also what runs without asking, what is watched, and who and which servers belong here.' },
};
export const clientRoleOf = (a: { mayApprove?: boolean; isOwner?: boolean }): ClientRole => a.isOwner ? 'owner' : a.mayApprove ? 'approve' : 'look';
export const rightsOf = (role: ClientRole) => ({ may: role !== 'look', isOwner: role === 'owner' });

/** The code in the address of an invitation, or nothing. The browser does not send this part of the address. */
export const codeIn = (hash: string) => /^#join\/([0-9a-f]{32})$/.exec(hash)?.[1] ?? '';
/** The same for the code of another device. */
export const deviceCodeIn = (hash: string) => /^#device\/([0-9a-f]{32})$/.exec(hash)?.[1] ?? '';
