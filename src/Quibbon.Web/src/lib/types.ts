// What the server sends. Fields with a question mark are missing from servers with an older version.

export type IncidentState = 'queued' | 'investigating' | 'waitingForApproval' | 'verifying' | 'needsYou' | 'answered' | 'resolved';

export interface Problem {
  id: string; title: string; state: IncidentState; openedAt?: string; resolvedAt?: string; ruleKey?: string | null;
  isProblem?: boolean; isSilent?: boolean; isCollected?: boolean; canBeSilent?: boolean; canIgnore?: boolean; isIgnored?: boolean; isQuietNow?: boolean; mayEndSoon?: boolean;
  identifiedBy?: 'nobody' | 'rules' | 'ai' | null; isAttack?: boolean; attacker?: string | null; attackerRange?: string | null;
  topic?: string; details?: string | null;
}
/** A problem with the server it is on. "fleet" is what was asked about all servers. */
export type PlacedProblem = Problem & { of: string };

export interface Use { answers: number; input: number; output: number; isEstimated: boolean }
export type Span = 'lastHour' | 'today' | 'week' | 'month' | 'total';
export type Tokens = Record<Span, Use> & { since: string };
export type Identified = Record<Span, { rules: number; ai: number }> & { since: string };
export interface OutsideSite { name: string; isUp: boolean | null; latencyMs: number; note?: string }

export interface Card {
  /** Its customer does not let the team look into it now. */
  isClosed?: boolean;
  name: string; group?: string; online: boolean; lastSeen: string; managed: boolean; signs?: boolean; problem?: string; version?: string; machine?: string; system?: string; dryRun?: boolean;
  cpu: number; memory: number; fullestDisk: number; os?: string; upSince?: string; diskFree?: number; networkIn?: number | null; networkOut?: number | null; trend?: number[];
  tokens?: Tokens | null; identified?: Identified | null; problems?: Problem[]; open: number; waiting: number; outside: OutsideSite[]; updateNotice?: string;
  /** Whose it is, for the team. Nothing: the team. */
  client?: { id: string; name: string } | null;
}
export type UpdateStep = 'waiting' | 'installing' | 'watching' | 'done' | 'failed' | 'notStarted';
export interface UpdateRun { startedAt: string; finishedAt?: string | null; isStopping?: boolean; servers: { name: string; step: UpdateStep; text?: string }[] }
export type Role = 'viewer' | 'operator' | 'administrator';
/** isForCustomers: customers look after their servers on this hub themselves, and the team may at most look. */
/** Who is signed in. Without an account it is whoever has the token, or a phone. */
export interface Me { name: string; role: Role; hasAccount: boolean; isClient?: boolean; isForCustomers?: boolean; client?: string | null; ai?: MyAi | null; aiKey?: AiKey | null; access?: Access | null; mayApprove?: boolean; isOwner?: boolean; mustSign?: boolean; approvalPage?: string | null }
/** Something that happened with a client. by is empty for somebody of a client when it was the team. */
export interface LogEntry { at: string; by: string; what: string; isTeam: boolean; server: string; detail: string; isForTeam: boolean }
/** For somebody of a client whose access has a last day. ask: whom to ask, if somebody wrote it down. */
export interface Access { lastDay: string; hasEnded: boolean; ask: string }
/** A client's own key for its AI. problem: why it did not work the last time, or nothing. */
export interface AiKey { lastFour: string; addedAt: string; problem?: string | null }
/** For somebody of a client whose AI has a limit. isNone: it is to have none. */
export interface MyAi { percent: number; resetsOn: string; isNone: boolean }
/** Somebody whose servers this hub looks after. Their people see only these servers. */
/** mostServers, monthlyAi: nothing means no limit. AI is in counted tokens. */
export interface Client { id: string; name: string; servers: string[]; mostServers?: number | null; monthlyAi?: number | null; lastDay?: string | null; teamLooksUntil?: string | null; isOwned?: boolean; ai?: AiUse | null; aiKey?: AiKey | null }
/** This month. amount: with what was granted on top. */
export interface AiUse { counted: number; answers: number; isEstimated: boolean; resetsOn: string; amount?: number | null; granted?: number | null; percent?: number | null }
/** client: the id of the client it belongs to. Empty: the team. The rest from "email" on is about alerts, which only the people of clients get here. */
export interface Account { id: string; name: string; role: Role; client?: string; addedAt: string; lastSignIn?: string | null; hasPassword: boolean; passkeys?: number; codeUntil?: string | null; isMe: boolean; email?: string; mailOn?: boolean; mayApprove?: boolean; browsers?: number; mailProblem?: string }
/** "hasOwner" without a name: its account is gone, so it does nothing any more. */
export interface WayIn { name?: string; hasOwner: boolean; owner?: string | null }
/** hasAlerts: the people of clients can get alerts. clients: null when this is no hub. entrance: the address where the people of clients sign in, or nothing. */
export interface People { accounts: Account[]; clients?: Client[] | null; entrance?: string; hasAlerts?: boolean; hasMail?: boolean; phones: WayIn[]; telegram?: WayIn | null }
export interface Fleet { isHub: boolean; me?: Me; phone?: string; id: string; port: number; waiting: number; terminal?: boolean; updates: UpdateRun | null; version?: string; servers: Card[] }

export interface Disk { name: string; usedPercent: number; freeBytes: number; totalBytes: number }
export interface Watch { id: string; findings: { title: string }[]; lines: string[]; problem?: string; hardening?: HardeningReport | null }
export interface HardeningItem { name: string; area: string; level: 'tip' | 'important' | 'urgent'; title: string; why: string; steps: { text: string; command: string }[]; isAccepted: boolean }
export interface HardeningReport { at: string; items: HardeningItem[]; checked: string[]; notChecked: string[] }
export interface Now {
  machine: { cpuPercent: number; memoryPercent: number; memoryAvailableBytes: number; memoryTotalBytes: number; disks: Disk[] };
  forecasts?: { name: string; days: number }[]; services: { name: string; state: string }[]; websites: { name: string; up: boolean; latencyMs: number }[]; watches?: Watch[];
}
export interface Measured { at: string; cpu: number; memory: number; networkIn?: number | null; networkOut?: number | null }
export interface Hour { at: string; cpu: number; highestCpu: number; memory: number; networkIn: number; networkOut: number; disks: Record<string, { usedBytes: number; totalBytes: number }>; websites: Record<string, { checks: number; up: number; ms: number }> }

export interface Automation {
  name: string; kind: string; task?: string; schedule: string; at?: string; everyMinutes?: number; next: string; days: string[]; isPaused: boolean; isOwn: boolean; reports?: boolean;
  last?: { id: string; openedAt: string; isQuiet: boolean; state: IncidentState } | null;
}
export interface Note { id: string; text: string; title?: string; by: string; at: string }
export interface Lesson { key: string; title: string; times: number; lastAt: string; unaided: number; fixes: { helped: number; failed: number; preview: string }[] }
export interface Memory { isForAi?: boolean; total?: number; notes: Note[]; lessons: Lesson[] }

export interface WatchedDisk { name: string; isOn: boolean; used?: number | null; free: number; percent?: number | null; freeGb?: number | null; usual: number; limit: string; isChosen: boolean; required?: boolean }
export interface Job { id: string; name: string; everyMinutes: number; lateMinutes: number; lastAt?: string | null; lastCode?: string; isLate: boolean; hasFailed: boolean }
export interface Backup { name: string; path: string; [more: string]: unknown }
export interface Watched {
  mayChange: boolean; logs?: string[]; attacks?: { isOn: boolean; logs: string[]; problem?: string }; services: { name: string; isAdded: boolean }[]; websites: { name: string; url: string; isAdded: boolean }[];
  off: string[]; hidden?: string[]; new?: { key: string; title: string }[]; disks?: WatchedDisk[]; kits?: { name: string; title: string; isAdded: boolean; canRestore?: boolean }[];
  certificates?: { name: string; isAdded: boolean }[]; backups?: { name: string; path: string; isAdded: boolean; hasTest?: boolean }[]; jobs?: Job[];
}
/** What a look around the server found. */
export interface Found {
  services?: string[]; websites?: { name: string; url: string; service: string; works: boolean; text: string }[]; kits?: { name: string; title: string }[];
  backups?: { backup: Backup; isRecent: boolean; text: string }[]; notes?: string[]; webLogs?: { name: string; requests: number }[]; attackGuard?: string;
  /** What else runs, for a person who looks for something that was not found. */
  others?: { name: string; title: string; isOfSystem?: boolean }[];
}

/** An action and its mode: ask, auto or off. */
export interface Choice { name: string; description: string; mode: string; alwaysAsks?: boolean; isFixed?: boolean }

export interface State {
  llm?: string; aiProblem?: string; readable?: { logs: string[]; services: string[] }; hasTimeline?: boolean; hasAllIncidents?: boolean; hasTrends?: boolean; dryRun?: boolean; timeZone?: string; helperProblem?: string; isBlockingBroken?: boolean; blockingProblem?: string; blocksByItself?: boolean | null; rulesFirst?: boolean | null; websiteRules?: boolean | null; updateNotice?: string;
  now?: Now | null; history: Measured[]; incidents: Problem[]; automations: Automation[];
  alerts?: { alertsItself: boolean; topics: { id: string; title: string; isOn: boolean }[]; problems: { id: string; title: string }[] };
  blocks: { address: string; until: string }[]; changes?: { id: string; title: string; at: string }[]; actions: Choice[]; choices?: Choice[]; memory?: Memory | null; watched?: Watched | null;
}

export interface Change { at: string; lastAt: string; kind: string; title: string; items: string[]; total: number; times: number }
export interface Diagnosis { summary: string; cause?: string; severity?: string; steps?: { text: string; command?: string }[] }
export interface Entry { at: string; kind: string; title: string; text: string }
/** effect: what it does, for somebody of a client who may decide on it. whyNot: why somebody of a client may not. */
export interface Proposal { id: string; action: string; arguments?: Record<string, unknown>; preview: string; estimate?: string; whyNot?: string; reason: string; state: 'pending' | 'running' | 'succeeded' | 'failed' | 'declined' | 'expired'; result?: string | null; helped?: boolean | null; effect?: string }
/** client: the id of the client whose servers a question is about. */
export interface Incident extends Problem { client?: string; entries: Entry[]; diagnosis?: Diagnosis | null; proposals: Proposal[]; tokens?: Use | null }

export interface StatusSite { server: string; site: string; label: string }
export interface StatusPage { id: string; title: string; note: string; sites: StatusSite[] }
export interface StatusPages { address: string; pages: StatusPage[]; choices: { server: string; site: string }[] }
export interface WeekPlan { isOn: boolean; day: string; at: string }
export interface WeekOf { name: string; lines: { kind: string; text: string }[]; problem?: string; isFine: boolean }

export type Kind = 'good' | 'warn' | 'bad' | 'quiet';
