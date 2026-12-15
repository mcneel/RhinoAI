import assert from 'node:assert/strict';
import test from 'node:test';
import { formatBytes, formatDuration, formatElapsed, formatTokens, imageLabel, prettyJson, relativeTime, summarize, timeTaken } from './format.ts';

test('relative time buckets', () => {
  const now = Date.parse('2026-09-03T12:00:00Z');
  const ago = (ms: number) => relativeTime(new Date(now - ms).toISOString(), now);

  assert.equal(ago(5_000), 'just now');
  assert.equal(ago(44_000), 'just now');
  assert.equal(ago(5 * 60_000), '5m ago');
  assert.equal(ago(3 * 3_600_000), '3h ago');
  assert.equal(ago(2 * 86_400_000), '2d ago');
  assert.equal(relativeTime('not a date', now), '');
});

test('token formatting', () => {
  assert.equal(formatTokens(0), '0');
  assert.equal(formatTokens(999), '999');
  assert.equal(formatTokens(1_500), '1.5k');
  assert.equal(formatTokens(41_200), '41k');
  assert.equal(formatTokens(2_400_000), '2.4M');
});

test('duration formatting', () => {
  assert.equal(formatDuration(410), '410ms');
  assert.equal(formatDuration(1_260), '1.3s');
  assert.equal(formatDuration(45_000), '45s');
  assert.equal(formatDuration(95_000), '1m 35s');
  assert.equal(formatDuration(59_600), '1m 0s');
  assert.equal(formatDuration(119_600), '2m 0s');
  assert.equal(formatDuration(3_599_600), '1h 0m');
  assert.equal(formatDuration(3_725_000), '1h 2m');
});

test('time taken spans a finished turn, and nothing else', () => {
  const start = '2026-09-03T12:00:00.0000000+00:00';
  assert.equal(timeTaken(start, '2026-09-03T12:02:14.0000000+00:00'), '2m 14s');
  assert.equal(timeTaken(start, undefined), null);
  assert.equal(timeTaken(start, start), null);
  assert.equal(timeTaken(start, 'not a date'), null);
  assert.equal(timeTaken('', '2026-09-03T12:02:14Z'), null);
});

test('elapsed formatting never shows a fraction or a negative', () => {
  assert.equal(formatElapsed(-50), '0s');
  assert.equal(formatElapsed(0), '0s');
  assert.equal(formatElapsed(8_900), '8s');
  assert.equal(formatElapsed(59_999), '59s');
  assert.equal(formatElapsed(60_000), '1:00');
  assert.equal(formatElapsed(65_000), '1:05');
  assert.equal(formatElapsed(3_725_000), '62:05');
});

test('byte formatting', () => {
  assert.equal(formatBytes(512), '512 B');
  assert.equal(formatBytes(2_048), '2 KB');
  assert.equal(formatBytes(3_500_000), '3.3 MB');
});

test('prettyJson passes strings through and never throws on a cycle', () => {
  assert.equal(prettyJson('already text'), 'already text');
  assert.equal(prettyJson({ a: 1 }), '{\n  "a": 1\n}');
  assert.equal(prettyJson(undefined), '');
  const cyclic: Record<string, unknown> = {};
  cyclic['self'] = cyclic;
  assert.equal(typeof prettyJson(cyclic), 'string');
});

test('a generated image gets a label, a named one keeps its name', () => {
  assert.equal(imageLabel('exec-91909287-454a-419b-86b5-6f883204d8cd.png'), 'Generated image');
  assert.equal(imageLabel('01a0a042-6444-7593-86ae-d6fe99ab2075.jpg'), 'Generated image');
  assert.equal(imageLabel('d41d8cd98f00b204e9800998ecf8427e.png'), 'Generated image');
  assert.equal(imageLabel('planarity-heatmap.png'), 'planarity-heatmap.png');
  assert.equal(imageLabel('living room render.png'), 'living room render.png');
  assert.equal(imageLabel('.png'), '.png');
});

test('summarize takes the first non-blank line and caps it', () => {
  assert.equal(summarize('\n\n  hello there \nsecond'), 'hello there');
  assert.equal(summarize('x'.repeat(80), 10), `${'x'.repeat(10)}…`);
  assert.equal(summarize('   \n  '), '');
});
