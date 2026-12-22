import {
  ArrowDownUp, Bot, Box, Braces, Clock, CopyMinus, FileDown, FileJson, FileUp, Filter, Globe, Hash, Hourglass, Layers, List,
  ListFilter, LogOut, Merge, OctagonX, Pencil, Play, ScanSearch, Scissors, Sparkles, Split, SquareTerminal, TextCursorInput, Type, Webhook,
  type LucideIcon,
} from 'lucide-react';

const icons: Record<string, LucideIcon> = {
  play: Play,
  clock: Clock,
  webhook: Webhook,
  split: Split,
  merge: Merge,
  hourglass: Hourglass,
  pencil: Pencil,
  list: List,
  layers: Layers,
  filter: Filter,
  scissors: Scissors,
  globe: Globe,
  text: Type,
  terminal: SquareTerminal,
  file: FileDown,
  'file-read': FileUp,
  braces: Braces,
  'file-json': FileJson,
  'list-filter': ListFilter,
  search: ScanSearch,
  sort: ArrowDownUp,
  dedupe: CopyMinus,
  stop: OctagonX,
  hash: Hash,
  bot: Bot,
  sparkles: Sparkles,
  form: TextCursorInput,
  output: LogOut,
};

export function NodeIcon({ name, size = 16 }: { name?: string; size?: number }) {
  const Icon = (name && icons[name]) || Box;
  return <Icon size={size} strokeWidth={2} aria-hidden />;
}
