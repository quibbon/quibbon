// What a person looks for on a page. It stays while they open an entry and come back.
import { isOn, type Period, type Wanted } from './filter.ts';

export class Filter implements Wanted {
  text = $state('');
  type = $state('');
  period = $state<Period>('');
  from = $state('');
  to = $state('');
  isOn = $derived(isOn(this));
  clear() { this.text = this.type = this.period = this.from = this.to = ''; }
}

const kept = new Map<string, Filter>();
/** @param page Such as "shop/problems". */
export function filterOf(page: string): Filter {
  let filter = kept.get(page);
  if (!filter) kept.set(page, filter = new Filter());
  return filter;
}
