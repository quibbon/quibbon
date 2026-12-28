<script lang="ts">
  // Lines over time on one scale. Pointing at them shows the values of that moment. A long time is shown with days.
  export interface Series { name: 'cpu' | 'memory' | 'in' | 'out'; label: string; values: (number | null)[]; highest?: (number | null)[] }
  export interface Mark { at: number; text: string; isBad?: boolean }
  let { title, lines, times, top, format, isLong = false, marks = [] }: { title: string; lines: Series[]; times: number[]; top: number; format: (value: number) => string; isLong?: boolean; marks?: Mark[] } = $props();

  let at = $state<number | null>(null);
  const text = (v: number | null | undefined) => v == null ? 'not measured' : format(v);
  const last = (s: Series) => s.values.findLast(v => v != null);
  const place = (i: number) => i / Math.max(1, times.length - 1) * 100;
  // A line has a gap where nothing was measured.
  const path = (values: (number | null)[]) => values.map((v, i) => v == null ? '' : `${values[i - 1] == null ? 'M' : 'L'}${place(i).toFixed(2)} ${(100 - Math.min(v, top) / top * 100).toFixed(2)}`).join('') || 'M0 0';
  const day = { month: 'short', day: 'numeric' } as const, hour = { hour: '2-digit', minute: '2-digit' } as const;
  const clock = (t: number) => new Date(t).toLocaleString([], isLong ? { ...day, ...hour } : hour);
  const first = $derived(times[0] ?? 0), end = $derived(times.at(-1) ?? 0);
  const seen = $derived(marks.filter(m => m.at >= first && m.at <= end).map(m => ({ ...m, x: (m.at - first) / Math.max(1, end - first) * 100 })));
  const x = $derived(at === null ? 0 : place(at)), near = $derived(at === null ? [] : seen.filter(m => Math.abs(m.x - x) < 1.5));
  function point(e: PointerEvent) {
    const box = (e.currentTarget as HTMLElement).getBoundingClientRect();
    at = Math.round(Math.min(1, Math.max(0, (e.clientX - box.left) / box.width)) * (times.length - 1));
  }
  const summary = $derived(`${title} since ${clock(first)}. ${lines.map(l => `${l.label}: now ${text(last(l))}, highest ${format(Math.max(...l.values.map(v => v ?? 0)))}`).join('. ')}`);
</script>
<section class="card">
  <header><h2>{title}</h2><div class="legend">{#each lines as l (l.label)}<span class="key {l.name}">{l.label} {text(last(l))}</span>{/each}</div></header>
  <div class="body">
    <div class="plot" role="img" aria-label={summary} onpointermove={point} onpointerleave={() => { at = null; }}>
      {#each [1, .5, 0] as part (part)}<div class="grid" style:top="{100 - part * 100}%"><span>{format(top * part)}</span></div>{/each}
      {#each seen as m, i (i)}<div class={['mark', m.isBad && 'bad']} style:left="{m.x}%"></div>{/each}
      <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">{#each lines as l (l.label)}<path class={l.name} d={path(l.values)} vector-effect="non-scaling-stroke" />{/each}</svg>
      {#if at !== null}
        <div class="cross" style:left="{x}%"></div>
        <div class="tip" style:left={x < 50 ? `calc(${x}% + 8px)` : 'auto'} style:right={x < 50 ? 'auto' : `calc(${100 - x}% + 8px)`}>
          <b>{new Date(times[at]!).toLocaleString([], isLong ? { weekday: 'short', ...day, ...hour } : { ...hour, second: '2-digit' })}</b>
          {#each lines as l (l.label)}<span class="key {l.name}">{l.label} {text(l.values[at])}{l.highest?.[at] == null ? '' : `, highest ${format(l.highest[at]!)}`}</span>{/each}
          {#each near as m, i (i)}<span class={m.isBad ? 'bad' : 'quiet'}>{m.text}</span>{/each}
        </div>
      {/if}
    </div>
    <div class="ends"><span>{clock(first)}</span><span>{clock(end)}</span></div>
  </div>
</section>
