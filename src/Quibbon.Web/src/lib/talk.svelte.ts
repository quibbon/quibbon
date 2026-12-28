// Questions, short messages, and the dialog that is open.
import type { Component } from 'svelte';

interface Question { title: string; text: string; yes: string; isDangerous?: boolean; answer: (yes: boolean) => void }
class Talk {
  question = $state.raw<Question | null>(null);
  notes = $state.raw<{ id: number; text: string; isBad: boolean }[]>([]);
  dialog = $state.raw<{ id: number; part: Component<any>; props: Record<string, unknown> } | null>(null);
}
export const talk = new Talk();
let last = 0;

/** Asks the person, and waits for the answer. */
export const ask = (title: string, text: string, yes: string, isDangerous = false) => new Promise<boolean>(done => {
  talk.question?.answer(false);
  talk.question = { title, text, yes, isDangerous, answer: said => { talk.question = null; done(said); } };
});

export function tell(text: string, isBad = false) {
  const id = ++last;
  talk.notes = [...talk.notes.filter(n => n.text !== text), { id, text, isBad }];
  setTimeout(() => forget(id), isBad ? 12000 : 5000);
}
export const forget = (id: number) => { talk.notes = talk.notes.filter(n => n.id !== id); };

export function open<P extends Record<string, unknown>>(part: Component<P>, props?: Omit<P, 'close'>) { talk.dialog = { id: ++last, part, props: props ?? {} }; }
