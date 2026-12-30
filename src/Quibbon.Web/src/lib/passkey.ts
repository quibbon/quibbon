// Passkeys, as the browser makes and uses them. The server writes the questions and checks the answers.
export type Question = { ticket: string; options: string };

export const canSign = typeof PublicKeyCredential !== 'undefined' && 'parseRequestOptionsFromJSON' in PublicKeyCredential;
export const tooOld = 'This browser is too old for passkeys. Update it, or use another one.';

/** Asks the device to sign the question, after a look at the face, the finger or the code of the screen lock. */
export async function sign(question: Question) {
  const key = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(JSON.parse(question.options)) }) as PublicKeyCredential;
  return { ticket: question.ticket, credential: JSON.stringify(key.toJSON()) };
}

/** Asks the device to make a passkey and keep it. */
export async function create(question: Question) {
  const key = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(JSON.parse(question.options)) }) as PublicKeyCredential;
  return { ticket: question.ticket, credential: JSON.stringify(key.toJSON()) };
}

/** The browser says the same when somebody cancels and when there is no passkey for this address. */
export const why = (e: unknown, device = 'device') => !(e instanceof Error) ? String(e) : e.name === 'NotAllowedError' ? `That was cancelled, or this ${device} has no passkey for this address.`
  : e.name === 'InvalidStateError' ? `This ${device} has a passkey for you already.` : e.message;

/** For everybody who creates one: the browser may ask in a window of its own, before the device does. */
export const keeper = 'A password manager may offer to keep the passkey, and then it works on every device where you use that password manager. Otherwise, choose the device itself.';

/** What to call a passkey, until the person says something better. It says where it was made, because a password manager may keep it. */
export function deviceName(agent: string) {
  const known: [RegExp, string][] = [[/iPhone/, 'iPhone'], [/iPad/, 'iPad'], [/Android/, 'Android phone'], [/Windows/, 'Windows PC'], [/Macintosh/, 'Mac'], [/Linux|CrOS/, 'Linux PC']];
  const device = known.find(([pattern]) => pattern.test(agent))?.[1];
  return device ? `Made on ${device}` : 'My passkey';
}
