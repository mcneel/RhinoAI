import type { TurnView } from './store.js';

export function replyText(turn: TurnView): string {
  const parts = turn
    .blocks.peek()
    .filter((view) => view.kind === 'text')
    .map((view) => view.text.peek());
  const error = turn.status.peek() === 'error' ? turn.error.peek() : undefined;
  if (error) parts.push(error);
  return parts.join('\n\n');
}
