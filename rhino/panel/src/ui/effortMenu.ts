import { el } from '../core/dom.js';
import type { Child } from '../core/dom.js';
import { t } from '../i18n/t.js';
import type { AgentInfo, EffortOption } from '../protocol/events.js';
import type { PanelContext } from './context.js';
import { icon } from './icons.js';

export function effortMenu(ctx: PanelContext): Child {
  const { store, ui } = ctx;

  const row = (agent: AgentInfo, option: EffortOption): Child =>
    el(
      'button',
      {
        class: 'menu-item',
        type: 'button',
        role: 'menuitemradio',
        'aria-checked': String(agent.effort === option.id),
        onClick: () => {
          ctx.send({ type: 'agent.effort', effort: option.id });
          ui.closeOverlay();
        },
      },
      el('span', { class: 'body' }, el('b', { text: option.label })),
      agent.effort === option.id ? el('span', { class: 'trail' }, icon('check', 14)) : null,
    );

  const body = (): Child => {
    const agent = store.activeAgent();
    if (agent === null) return el('div', { class: 'menu-note', text: () => t('effort.noAgent') });
    // Every agent lists "default", so a single option leaves nothing to choose.
    if (agent.efforts.length < 2) return el('div', { class: 'menu-note', text: () => t('effort.none', agent.label) });
    return agent.efforts.map((option) => row(agent, option));
  };

  return [
    el('div', { class: 'menu-catcher', onClick: () => ui.closeOverlay() }),
    el(
      'div',
      { class: 'mention-menu effort-menu', role: 'menu' },
      el('div', { class: 'menu-head', text: () => t('effort.menuHead') }),
      body,
    ),
  ];
}
