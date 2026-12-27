// What the LLM wrote: paragraphs, lists and `names`, some models also 'sudo commands', **bold** and blocks of code. Everything else stays text, so no
// link, picture or script can come out of a log that it read.

export interface Piece { kind: 'text' | 'code' | 'bold'; text: string }
export const pieces = (line: string): Piece[] => line.split(/(`[^`]+`|\*\*[^*]+\*\*|'sudo [^'\n]+')/).filter(p => p !== '').map(p =>
  p.length > 2 && (p.startsWith('`') && p.endsWith('`') || p.startsWith("'sudo ")) ? { kind: 'code', text: p.slice(1, -1) }
    : p.length > 4 && p.startsWith('**') && p.endsWith('**') ? { kind: 'bold', text: p.slice(2, -2) } : { kind: 'text', text: p });

export interface Block { kind: 'p' | 'ul' | 'ol' | 'code'; lines: string[]; start?: number }
export function blocks(text: string): Block[] {
  const parts: Block[] = [];
  let list = null as Block | null, lines: string[] = [], code = null as string[] | null;
  const flush = () => { if (lines.length > 0) parts.push({ kind: 'p', lines: [lines.join('\n')] }); lines = []; };
  for (const line of text.replaceAll('\r', '').split('\n')) {
    if (line.trim().startsWith('```')) {
      if (code === null) { flush(); list = null; code = []; } else { parts.push({ kind: 'code', lines: [code.join('\n')] }); code = null; }
      continue;
    }
    if (code !== null) { code.push(line); continue; }
    const item = /^\s*(?:[-*•]|(\d+)[.)])\s+(.*)$/.exec(line);
    if (item) {
      flush();
      const kind = item[1] ? 'ol' : 'ul';
      if (list?.kind !== kind) parts.push(list = item[1] ? { kind, lines: [], start: Number(item[1]) } : { kind, lines: [] });
      list.lines.push(item[2] ?? '');
      continue;
    }
    if (line.trim() === '') { flush(); continue; }
    if (list !== null && lines.length === 0 && /^\s/.test(line)) { list.lines.push(`${list.lines.pop()}\n${line.trim()}`); continue; }
    list = null;
    lines.push(line.replace(/^#+\s+/, ''));
  }
  if (code !== null) parts.push({ kind: 'code', lines: [code.join('\n')] });
  flush();
  return parts;
}
