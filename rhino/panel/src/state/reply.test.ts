import assert from 'node:assert/strict';
import test from 'node:test';
import type { TurnStatus } from '../protocol/events.ts';
import { replyText } from './reply.ts';
import { Store } from './store.ts';

function endedTurn(status: TurnStatus, error?: string, text?: string) {
  const store = new Store();
  store.apply({
    type: 'turn.begin',
    turn: { id: 't', prompt: 'p', attachments: [], context: [], startedAt: '', status: 'running', usage: null, plan: [], undoable: false,
      blocks: text ? [{ kind: 'text', id: 'b', text, at: '' }] : [] },
  });
  store.apply({ type: 'turn.end', turnId: 't', status, completedAt: '', ...(error ? { error } : {}) });
  const turn = store.turns()[0];
  assert.ok(turn);
  return turn;
}

test('a turn that failed before replying copies its error', () => {
  assert.equal(replyText(endedTurn('error', 'Rate limited.')), 'Rate limited.');
});

test('a turn that failed mid-reply copies the reply then the error', () => {
  assert.equal(replyText(endedTurn('error', 'Connection lost.', 'Partial answer')), 'Partial answer\n\nConnection lost.');
});

test('a turn that finished copies only its reply', () => {
  assert.equal(replyText(endedTurn('ok', undefined, 'All good')), 'All good');
});
