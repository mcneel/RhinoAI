import { el } from '../core/dom.js';
import type { Child } from '../core/dom.js';
import { t } from '../i18n/t.js';
import type { UsageLimitInfo } from '../protocol/events.js';
import { resetTime } from '../state/format.js';
import type { PanelContext } from './context.js';
import { icon } from './icons.js';

const HIGH_PERCENT = 75;

function usedPercent(limit: UsageLimitInfo): number {
  if (limit.reached) return 100;
  return Math.min(100, Math.max(0, limit.usedPercent ?? 0));
}

function level(limit: UsageLimitInfo): string {
  if (limit.reached) return ' full';
  return usedPercent(limit) >= HIGH_PERCENT ? ' high' : '';
}

function amount(limit: UsageLimitInfo): string {
  if (limit.reached) return t('usage.reached');
  return limit.usedPercent === undefined ? '' : t('usage.percent', limit.usedPercent);
}

function row(limit: UsageLimitInfo): Child {
  const resetsAt = limit.resetsAt;
  return el(
    'div',
    { class: `usage-row${level(limit)}` },
    el('div', { class: 'usage-line' }, el('b', { text: limit.label }), el('span', { text: () => amount(limit) })),
    el(
      'div',
      {
        class: 'usage-bar',
        role: 'progressbar',
        'aria-label': limit.label,
        'aria-valuemin': '0',
        'aria-valuemax': '100',
        'aria-valuenow': String(usedPercent(limit)),
      },
      el('div', { class: 'usage-fill', style: { width: `${usedPercent(limit)}%` } }),
    ),
    resetsAt ? el('span', { class: 'usage-reset', text: () => t('usage.resets', resetTime(resetsAt)) }) : null,
  );
}

export function usageMenu(ctx: PanelContext): Child {
  const { store, ui } = ctx;

  const body = (): Child => {
    const usage = store.usage();
    if (usage === null) return el('div', { class: 'menu-note', text: () => t('usage.loading') });
    if (usage.limits.length === 0) return el('div', { class: 'menu-note', text: usage.note ?? '' });
    return usage.limits.map(row);
  };

  return el(
    'div',
    { class: 'mention-menu usage-menu', role: 'dialog', 'aria-label': () => t('usage.title') },
    el(
      'div',
      { class: 'usage-head' },
      el('b', { text: () => t('usage.title') }),
      el('span', { class: 'usage-agent', text: () => store.usage()?.agent ?? '' }),
      el(
        'button',
        { class: 'icon-btn', type: 'button', title: () => t('usage.close'), 'aria-label': () => t('usage.close'), onClick: () => ui.closeOverlay() },
        icon('close', 14),
      ),
    ),
    body,
  );
}
