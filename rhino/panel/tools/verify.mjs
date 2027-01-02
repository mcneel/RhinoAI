// Black-box checks against the built panel in a real browser: markdown, highlighting, layout at
// docked widths, streaming, and the one architectural claim worth asserting - that an earlier turn
// is never rebuilt when a later one streams.
//
// Uses the locally installed Chrome via puppeteer-core. Skips (exit 0) when no browser is found, so
// it is safe in an environment without one. Pass --shots to also write dist/shots/*.png.

import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const page_url = `file://${resolve(root, 'dist/panel.html')}`;
const shots = process.argv.includes('--shots');
const shotDir = resolve(root, 'dist/shots');

const CANDIDATES = [
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge',
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  '/usr/bin/google-chrome',
  '/usr/bin/chromium',
];

const executablePath = process.env.CHROME_PATH ?? CANDIDATES.find((p) => existsSync(p));
if (!executablePath) {
  console.log('verify: no Chrome/Edge found, skipping browser checks');
  process.exit(0);
}
if (!existsSync(resolve(root, 'dist/panel.html'))) {
  console.error('verify: dist/panel.html is missing, run `npm run build` first');
  process.exit(1);
}

let puppeteer;
try {
  puppeteer = (await import('puppeteer-core')).default;
} catch {
  console.log('verify: puppeteer-core is not installed, skipping browser checks');
  process.exit(0);
}

const failures = [];
const check = (name, ok, detail = '') => {
  if (ok) console.log(`  ok    ${name}`);
  else {
    console.log(`  FAIL  ${name}${detail ? ` - ${detail}` : ''}`);
    failures.push(name);
  }
};

const wait = (ms) => new Promise((r) => setTimeout(r, ms));

/** Polls a page expression or function; returns the first truthy result, or null on timeout. */
async function until(page, fnOrExpression, timeoutMs = 4000, everyMs = 60) {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const value = await page.evaluate(fnOrExpression);
    if (value) return value;
    if (Date.now() > deadline) return null;
    await wait(everyMs);
  }
}

const browser = await puppeteer.launch({
  executablePath,
  headless: true,
  timeout: 30000,
  args: ['--no-sandbox', '--disable-gpu', '--force-color-profile=srgb'],
});

try {
  const page = await browser.newPage();
  page.setDefaultTimeout(8000);
  await page.setViewport({ width: 1180, height: 880, deviceScaleFactor: shots ? 2 : 1 });

  const consoleProblems = [];
  page.on('console', (m) => { if (m.type() === 'error') consoleProblems.push(m.text()); });
  page.on('pageerror', (e) => consoleProblems.push(String(e.message)));
  page.on('error', (e) => consoleProblems.push(`crash: ${e.message}`));

  if (shots) mkdirSync(shotDir, { recursive: true });
  const shot = async (name) => { if (shots) await page.screenshot({ path: resolve(shotDir, `${name}.png`) }); };

  await page.goto(page_url, { waitUntil: 'domcontentloaded' });
  await wait(800);
  await shot('01-seeded');

  const type = async (text) => {
    await page.click('.composer textarea');
    await page.type('.composer textarea', text, { delay: 2 });
  };

  // ---------------------------------------------------------------- markdown
  const md = await page.evaluate(() => {
    const q = (s) => document.querySelectorAll(s).length;
    return {
      strong: q('.msg-agent strong'),
      inlineCode: q('.msg-agent p code'),
      bullets: q('.msg-agent ul li'),
      quote: q('.msg-agent blockquote'),
      tableRows: q('.msg-agent .md-table tbody tr'),
      tableHeads: q('.msg-agent .md-table th'),
      rawPipes: [...document.querySelectorAll('.msg-agent p')].filter((p) => p.textContent.includes('| ---')).length,
      strayMarkers: [...document.querySelectorAll('.msg-agent')].filter((m) => /\*\*|`{1,3}/.test(m.textContent)).length,
      spacedLink: [...document.querySelectorAll('.msg-agent a')].filter((a) =>
        a.getAttribute('href')?.endsWith('/Rhino renders/planarity heatmap.png'),
      ).length,
      rawDestinations: [...document.querySelectorAll('.msg-agent')].filter((m) => m.textContent.includes('](<')).length,
    };
  });
  check('markdown renders bold', md.strong > 0);
  check('markdown renders inline code', md.inlineCode > 0);
  check('markdown renders bullet lists', md.bullets >= 4);
  check('markdown renders blockquotes', md.quote > 0);
  check('markdown renders tables', md.tableRows >= 3 && md.tableHeads === 3, JSON.stringify(md));
  check('table syntax is not left as a paragraph', md.rawPipes === 0);
  check('no unconsumed markdown markers leak into text', md.strayMarkers === 0);
  check('a bracketed destination carries a path with a space in it', md.spacedLink === 1, JSON.stringify(md));
  check('a bracketed destination is not left as literal text', md.rawDestinations === 0);

  // ------------------------------------------------------------ image block
  const picture = await page.evaluate(() => {
    const block = document.querySelector('.img-block');
    const img = block?.querySelector('img');
    return {
      blocks: document.querySelectorAll('.img-block').length,
      name: block?.querySelector('figcaption .name')?.textContent ?? '',
      size: block?.querySelector('figcaption .size')?.textContent ?? '',
      save: block?.querySelectorAll('.img-save').length ?? 0,
      wide: img ? Math.round(img.getBoundingClientRect().width) : 0,
      column: block ? Math.round(block.getBoundingClientRect().width) : 0,
      popOut: block?.querySelectorAll('.img-frame .img-open').length ?? 0,
    };
  });
  check('an image the agent produced draws as its own block', picture.blocks >= 1);
  check('the image block names the file, its pixels and its size',
    picture.name.endsWith('.png') && /× \d+ · [\d.]+ (MB|KB)/.test(picture.size), JSON.stringify(picture));
  check('the image block offers a save button', picture.save === 1);
  check('the image fills the transcript column', picture.wide > 0 && picture.wide === picture.column,
    JSON.stringify(picture));
  check('the image carries a pop-out button over its corner', picture.popOut === 1, JSON.stringify(picture));

  // -------------------------------------------------------------- time taken
  const took = await page.evaluate(() => [...document.querySelectorAll('.turn-foot .when')].map((n) => n.textContent));
  check('a finished turn says how long it took', took.join(', ') === '38s, 1m 34s', JSON.stringify(took));

  // ------------------------------------------------------- tool cards / json
  await page.click('.tool-toggle');
  await wait(200);
  const json = await page.evaluate(() => ({
    keys: document.querySelectorAll('.tool-body .tok-attr').length,
    strings: document.querySelectorAll('.tool-body .tok-str').length,
    preview: document.querySelectorAll('.tool-body .pv-table tbody tr').length,
  }));
  check('tool arguments are highlighted as json', json.keys >= 2 && json.strings >= 1, JSON.stringify(json));
  check('a table result renders as a table, not json', json.preview >= 3);
  await shot('02-tool-expanded');
  await page.click('.tool-toggle');

  // ------------------------------------------------ streaming + reconciliation
  await page.evaluate(() => {
    // Tag every existing turn so we can tell a survivor from a rebuild.
    document.querySelectorAll('.turn').forEach((t, i) => { t.dataset.probe = `probe-${i}`; });
  });
  const before = await page.evaluate(() => document.querySelectorAll('.turn').length);

  await type('Build a parametric facade in Grasshopper');
  await page.keyboard.press('Enter');

  // Catch the caret while the first assistant run is still arriving, and tag that exact element so
  // the next sample proves the delta grew it rather than replacing it.
  const streaming = await until(page, () => {
    const block = document.querySelector('.msg-agent.streaming');
    if (!block) return null;
    block.dataset.probe = 'streaming-block';
    return { length: block.textContent.length };
  });
  check('the live block shows a streaming caret', streaming !== null);

  const baseline = streaming?.length ?? 0;
  const grown = await until(
    page,
    `(() => {
       const block = document.querySelector('.msg-agent[data-probe="streaming-block"]');
       if (!block) return null;
       const length = block.textContent.length;
       return length > ${baseline} ? { length } : null;
     })()`,
  );
  check('a delta grows the same element in place', grown !== null, `stuck at ${baseline} chars`);

  const mid = await page.evaluate(() => ({
    turns: document.querySelectorAll('.turn').length,
    probesKept: document.querySelectorAll('.turn[data-probe]').length,
    thinking: document.querySelectorAll('.status-strip').length,
    stopButton: document.querySelectorAll('.send.stop').length,
    tools: document.querySelectorAll('.tool').length,
    running: document.querySelectorAll('.turn.running').length,
    runningTook: document.querySelectorAll('.turn.running .turn-foot .when').length,
  }));
  check('a new turn is appended', mid.turns === before + 1, `${before} -> ${mid.turns}`);
  check('a running turn claims no time taken', mid.running === 1 && mid.runningTook === 0, JSON.stringify(mid));
  check('earlier turns are not rebuilt', mid.probesKept === before, `${mid.probesKept}/${before} survived`);
  check('a status strip reports progress', mid.thinking === 1);
  check('send becomes stop while running', mid.stopButton === 1);
  await shot('03-streaming');

  const later = await until(
    page,
    `(() => {
       const count = document.querySelectorAll('.tool').length;
       return count > ${mid.tools} ? { count } : null;
     })()`,
    8000,
  );
  check('tool calls append as the turn proceeds', later !== null, `stuck at ${mid.tools} cards`);
  check('earlier turns still are not rebuilt mid-turn',
    (await page.evaluate(() => document.querySelectorAll('.turn[data-probe]').length)) === before);

  // Autoscroll runs off a ResizeObserver, which fires after layout, so assert that it settles
  // pinned rather than that it is pinned at one arbitrary instant.
  const pinned = await until(
    page,
    `(() => {
       const t = document.querySelector('.transcript');
       const gap = t.scrollHeight - t.scrollTop - t.clientHeight;
       return gap < 30 ? { gap } : null;
     })()`,
    2000,
  );
  check('the transcript settles pinned to the tail', pinned !== null, 'never reached the bottom');

  // The counterpart: a real gesture must still unpin, or the user cannot read back mid-turn.
  const centre = await page.evaluate(() => {
    const r = document.querySelector('.transcript').getBoundingClientRect();
    return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
  });
  await page.mouse.move(centre.x, centre.y);
  await page.mouse.wheel({ deltaY: -400 });
  const unpinned = await until(page, `document.querySelectorAll('.jump button').length === 1 ? { shown: true } : null`, 3000);
  check('scrolling up unpins and offers a jump back', unpinned !== null);

  if (unpinned) {
    await page.click('.jump button');
    const repinned = await until(
      page,
      `(() => {
         const t = document.querySelector('.transcript');
         return document.querySelectorAll('.jump').length === 0 &&
           t.scrollHeight - t.scrollTop - t.clientHeight < 30 ? { back: true } : null;
       })()`,
      3000,
    );
    check('the jump pill returns to the tail and re-pins', repinned !== null);
  }

  // ------------------------------------------------------------------- escape
  await page.click('.composer textarea');
  await page.keyboard.press('Escape');
  await wait(300);
  const cancelled = await page.evaluate(() => ({
    stop: document.querySelectorAll('.send.stop').length,
    cancelledNote: [...document.querySelectorAll('.lifecycle')].some((n) => n.textContent === 'stopped'),
  }));
  check('escape cancels the running turn', cancelled.stop === 0 && cancelled.cancelledNote);

  // ------------------------------------------------------- composer affordances
  await type('/');
  await wait(250);
  const slash = await page.evaluate(() => document.querySelectorAll('.mention-menu .menu-item').length);
  check('slash opens the command menu', slash >= 4, `${slash} commands`);
  await page.keyboard.press('Escape');
  await wait(150);

  await type('@');
  await wait(250);
  const mention = await page.evaluate(() => document.querySelectorAll('.mention-menu .menu-item').length);
  check('at opens the context menu', mention >= 4, `${mention} items`);
  await page.keyboard.press('Enter');
  await wait(250);
  const chip = await page.evaluate(() => ({
    chips: document.querySelectorAll('.composer .chip.accent').length,
    draft: document.querySelector('.composer textarea').value,
  }));
  check('picking context adds a chip and clears the token', chip.chips === 1 && !chip.draft.includes('@'), JSON.stringify(chip));
  await shot('04-context');

  // ------------------------------------------------- focus leaving the panel
  const blurPanel = async () => {
    await page.evaluate(() => window.dispatchEvent(new Event('blur')));
    await wait(150);
  };
  const open = () => page.evaluate(() => ({
    composerMenu: document.querySelectorAll('.mention-menu:not(.mcp-menu)').length,
    agents: document.querySelectorAll('.popover').length,
    mcps: document.querySelectorAll('.mcp-menu').length,
    history: document.querySelectorAll('.drawer').length,
    draft: document.querySelector('.composer textarea').value,
  }));

  await type('/');
  await wait(250);
  await blurPanel();
  const slashBlurred = await open();
  check('the command menu closes when focus leaves the panel, keeping the draft',
    slashBlurred.composerMenu === 0 && slashBlurred.draft === '/', JSON.stringify(slashBlurred));
  await page.click('.composer textarea');
  await wait(150);
  check('clicking back into the composer reopens the command menu', (await open()).composerMenu === 1);
  await page.keyboard.press('Escape');
  await wait(150);

  await type('@');
  await wait(250);
  const mentionOpen = (await open()).composerMenu;
  await blurPanel();
  check('the context menu closes when focus leaves the panel',
    mentionOpen === 1 && (await open()).composerMenu === 0, `open ${mentionOpen}`);
  await page.$eval('.composer textarea', (input) => {
    input.value = '';
    input.dispatchEvent(new Event('input', { bubbles: true }));
  });

  await page.click('.agent-chip');
  await wait(250);
  const agentsOpen = (await open()).agents;
  await blurPanel();
  check('the agent menu closes when focus leaves the panel',
    agentsOpen === 1 && (await open()).agents === 0, `open ${agentsOpen}`);

  await page.click('.composer-actions .icon-btn');
  await wait(250);
  const mcpsOpen = (await open()).mcps;
  await blurPanel();
  check('the MCP menu closes when focus leaves the panel',
    mcpsOpen === 1 && (await open()).mcps === 0, `open ${mcpsOpen}`);

  await page.evaluate(() => [...document.querySelectorAll('.header .icon-btn')][0].click());
  await wait(300);
  await blurPanel();
  check('history stays open when focus leaves the panel', (await open()).history === 1);
  await page.keyboard.press('Escape');
  await wait(150);

  await type('/usage');
  await wait(200);
  await page.keyboard.press('Enter');
  await wait(150);
  const usageLoading = await page.evaluate(() => document.querySelector('.usage-menu .menu-note')?.textContent ?? null);
  check('/usage opens the usage panel while the host reads', usageLoading !== null, `${usageLoading}`);
  const usageRows = await until(page, () => document.querySelectorAll('.usage-menu .usage-row').length, 3000);
  check('the usage panel lists each limit', usageRows === 3, `${usageRows} rows`);
  await blurPanel();
  const usage = await page.evaluate(() => ({
    open: document.querySelectorAll('.usage-menu').length,
    barsMatch: [...document.querySelectorAll('.usage-menu .usage-row')].every((row) =>
      row.querySelector('.usage-line span')?.textContent === `${parseInt(row.querySelector('.usage-fill')?.style.width ?? '', 10)}% used`),
    draft: document.querySelector('.composer textarea').value,
  }));
  check('the usage panel stays open when focus leaves the panel', usage.open === 1 && usage.draft === '', JSON.stringify(usage));
  check('each usage bar is as long as its percentage', usage.barsMatch, JSON.stringify(usage));
  await shot('04b-usage');
  await page.click('.usage-head .icon-btn');
  await wait(150);
  check('the usage panel closes from its close button', (await page.evaluate(() => document.querySelectorAll('.usage-menu').length)) === 0);

  const effortRows = () => page.evaluate(() =>
    [...document.querySelectorAll('.effort-menu .menu-item')].map((row) => ({
      label: row.querySelector('b')?.textContent ?? '',
      checked: row.getAttribute('aria-checked') === 'true',
    })));
  await type('/effort');
  await wait(200);
  await page.keyboard.press('Enter');
  await wait(150);
  const effortsBefore = await effortRows();
  check('/effort lists the active agent\'s levels with the current one checked',
    effortsBefore.length === 6 && effortsBefore.filter((row) => row.checked).map((row) => row.label).join() === 'Default',
    JSON.stringify(effortsBefore));
  await page.evaluate(() =>
    [...document.querySelectorAll('.effort-menu .menu-item')].find((row) => row.querySelector('b')?.textContent === 'High')?.click());
  await wait(150);
  check('picking an effort closes the menu', (await page.evaluate(() => document.querySelectorAll('.effort-menu').length)) === 0);
  await type('/effort');
  await wait(200);
  await page.keyboard.press('Enter');
  await wait(150);
  const effortsAfter = await effortRows();
  check('the picked effort is the one checked next time',
    effortsAfter.filter((row) => row.checked).map((row) => row.label).join() === 'High', JSON.stringify(effortsAfter));
  await page.click('.menu-catcher');
  await wait(150);

  // ------------------------------------------------------------------- layout
  for (const [label, preset] of [['narrow', 'Narrow'], ['docked', 'Docked'], ['wide', 'Wide'], ['full', 'Full']]) {
    await page.evaluate((p) => {
      [...document.querySelectorAll('.devbar button')].find((b) => b.textContent === p)?.click();
    }, preset);
    await wait(350);
    const overflow = await page.evaluate(() => {
      const t = document.querySelector('.transcript');
      const c = document.querySelector('.composer');
      return {
        transcript: t.scrollWidth - t.clientWidth,
        composer: c.scrollWidth - c.clientWidth,
        width: Math.round(document.querySelector('.panel').getBoundingClientRect().width),
      };
    });
    check(`no horizontal overflow at ${label} (${overflow.width}px)`, overflow.transcript <= 1 && overflow.composer <= 1, JSON.stringify(overflow));
  }
  await page.evaluate(() => {
    [...document.querySelectorAll('.devbar button')].find((b) => b.textContent === 'Docked')?.click();
  });

  // -------------------------------------------------------------- question card
  await page.evaluate(() => {
    [...document.querySelectorAll('.header .icon-btn')][1].click();
  });
  await wait(300);
  const empty = await page.evaluate(() => ({
    starters: document.querySelectorAll('.starter').length,
    turns: document.querySelectorAll('.turn').length,
  }));
  check('a new conversation shows the empty state', empty.turns === 0 && empty.starters === 3, JSON.stringify(empty));

  await type('audit the selected objects');
  await page.keyboard.press('Enter');
  await wait(9000);
  const question = await page.evaluate(() => {
    const composer = document.querySelector('.composer').getBoundingClientRect();
    const overComposer = document.elementFromPoint(composer.x + composer.width / 2, composer.y + composer.height / 2);
    const transcript = document.querySelector('.transcript').getBoundingClientRect();
    const overTranscript = document.elementFromPoint(transcript.x + transcript.width / 2, transcript.y + 8);
    return {
      scrims: document.querySelectorAll('.ask-scrim').length,
      cards: document.querySelectorAll('.ask').length,
      pages: document.querySelectorAll('.ask-page').length,
      steps: document.querySelectorAll('.ask .steps i').length,
      count: document.querySelector('.ask-count')?.textContent,
      options: document.querySelectorAll('.ask .opts input').length,
      dontKnow: document.querySelector('.ask .synth label span')?.textContent,
      backHidden: document.querySelector('.ask-row .btn:not(.ghost):not(.primary)')?.hidden,
      nextLabel: document.querySelector('.ask .btn.primary')?.textContent,
      nextDisabled: document.querySelector('.ask .btn.primary')?.disabled,
      cancelLabel: document.querySelector('.ask .btn.ghost')?.textContent,
      composerReachable: !document.querySelector('.ask-scrim').contains(overComposer),
      transcriptReachable: !document.querySelector('.ask-scrim').contains(overTranscript),
      inHeader: document.querySelector('.header').contains(document.querySelector('.ask-scrim')),
      focusInCard: document.querySelector('.ask').contains(document.activeElement),
      activeTag: document.activeElement?.tagName,
      activeClass: document.activeElement?.className,
      failedCard: document.querySelectorAll('.tool.failed').length,
      failedOpen: document.querySelectorAll('.tool.failed .tool-error').length,
      thinking: document.querySelectorAll('.status-strip').length,
    };
  });
  // A batch is paged, not stacked: one card showing one question at a time.
  check('a batch of questions opens one paged card',
    question.scrims === 1 && question.cards === 1 && question.pages === 1
    && question.steps === 2 && question.count === 'Question 1 of 2'
    && question.options === 3, JSON.stringify(question));
  check('the overlay blocks the composer and the transcript',
    question.composerReachable === false && question.transcriptReachable === false && question.inHeader === false,
    JSON.stringify(question));
  check('the first page offers no Back', question.backHidden === true);
  check('focus moves into the card, so the composer caret is not left blinking behind the scrim',
    question.focusInCard === true, `${question.activeTag}.${question.activeClass}`);
  check('the way out is Cancel, not Skip', question.cancelLabel === 'Cancel', question.cancelLabel);

  // A 1px band of a different cursor is a flicker you cannot rest in, so every band has to be
  // wide enough to land on: gaps between clickable rows must belong to a row, not the container.
  const bands = await page.evaluate(() => {
    const card = document.querySelector('.ask').getBoundingClientRect();
    const x = card.x + card.width / 2;
    const runs = [];
    for (let y = Math.ceil(card.y); y < card.y + card.height; y++) {
      const node = document.elementFromPoint(x, y);
      const cursor = node ? getComputedStyle(node).cursor : 'none';
      const last = runs[runs.length - 1];
      if (last && last.cursor === cursor) last.px++;
      else runs.push({ cursor, px: 1 });
    }
    return runs;
  });
  check('the pointer never crosses a sliver band over the card',
    bands.every((band) => band.px >= 8), JSON.stringify(bands));
  check('Next is offered before the last page', question.nextLabel === 'Next', question.nextLabel);
  check('Next stays disabled until the page is answered', question.nextDisabled === true);
  check('every page offers "I don\'t know"', question.dontKnow === "I don't know", question.dontKnow);
  check('a failed tool call auto-expands its error', question.failedCard === 1 && question.failedOpen === 1);
  check('no thinking cue while blocked on the question', question.thinking === 0);
  await shot('05-question');

  // "I don't know" is an ANSWER: it arms Next rather than cancelling the question.
  await page.evaluate(() => document.querySelector('.ask .synth label').click());
  await wait(150);
  const deferred = await page.evaluate(() => ({
    nextDisabled: document.querySelector('.ask .btn.primary').disabled,
    optionsChecked: [...document.querySelectorAll('.ask .opts input')].filter((i) => i.checked).length,
  }));
  check('"I don\'t know" answers the page and clears any pick',
    deferred.nextDisabled === false && deferred.optionsChecked === 0, JSON.stringify(deferred));

  // Picking a real option retracts it, and the two must never both be set.
  await page.evaluate(() => document.querySelector('.ask .opts label').click());
  await wait(150);
  const retracted = await page.evaluate(() => ({
    dontKnowChecked: document.querySelector('.ask .synth input').checked,
    optionsChecked: [...document.querySelectorAll('.ask .opts input')].filter((i) => i.checked).length,
  }));
  check('picking an option retracts "I don\'t know"',
    retracted.dontKnowChecked === false && retracted.optionsChecked === 1, JSON.stringify(retracted));

  await page.evaluate(() => document.querySelector('.ask .btn.primary').click());
  await wait(400);
  const second = await page.evaluate(() => ({
    pages: document.querySelectorAll('.ask-page').length,
    count: document.querySelector('.ask-count')?.textContent,
    backHidden: document.querySelector('.ask-row .btn:not(.ghost):not(.primary)')?.hidden,
    nextLabel: document.querySelector('.ask .btn.primary')?.textContent,
    stepsDone: document.querySelectorAll('.ask .steps i.done').length,
  }));
  check('Next turns the page rather than opening a second card',
    second.pages === 1 && second.count === 'Question 2 of 2', JSON.stringify(second));
  check('the last page offers Back and Answer all',
    second.backHidden === false && second.nextLabel === 'Answer all', JSON.stringify(second));
  check('the stepper marks the answered page', second.stepsDone === 1, JSON.stringify(second));

  // Keyboard reaches the card only while focus is inside it, so Escape is the cheapest proof.
  await page.keyboard.press('Escape');
  await wait(250);
  check('Escape cancels from the keyboard', (await page.evaluate(() => document.querySelectorAll('.ask').length)) === 0);

  await page.evaluate(() => [...document.querySelectorAll('.header .icon-btn')][1].click());
  await wait(300);
  await type('audit the selected objects');
  await page.keyboard.press('Enter');
  await wait(9000);
  await page.evaluate(() => document.querySelector('.ask .opts label').click());
  await wait(150);
  await page.keyboard.press('Enter');
  await wait(400);
  check('Enter turns the page from the keyboard',
    (await page.evaluate(() => document.querySelector('.ask-count')?.textContent)) === 'Question 2 of 2');

  await page.evaluate(() => document.querySelector('.ask .opts label').click());
  await wait(150);
  await page.evaluate(() => document.querySelector('.ask .btn.primary').click());
  await wait(3500);
  const answered = await page.evaluate(() => ({
    scrims: document.querySelectorAll('.ask-scrim').length,
    tools: document.querySelectorAll('.tool').length,
  }));
  check('answering closes the overlay and the turn continues', answered.scrims === 0 && answered.tools >= 3, JSON.stringify(answered));
  await shot('06-answered');

  // ------------------------------------------------------------------- history
  // Leave the transcript scrolled up first: the resume below must not inherit that position.
  const seat = await page.evaluate(() => {
    const r = document.querySelector('.transcript').getBoundingClientRect();
    return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
  });
  await page.mouse.move(seat.x, seat.y);
  await page.mouse.wheel({ deltaY: -3000 });
  await wait(300);

  await page.evaluate(() => [...document.querySelectorAll('.header .icon-btn')][0].click());
  await wait(300);
  const history = await page.evaluate(() => document.querySelectorAll('.convo').length);
  check('history lists saved conversations', history === 3, `${history} rows`);
  await page.type('.drawer input', 'renaming');
  await wait(250);
  const filtered = await page.evaluate(() => document.querySelectorAll('.convo').length);
  check('history search filters', filtered === 1, `${filtered} rows`);
  await page.evaluate(() => document.querySelector('.convo').click());
  await wait(400);
  const review = await page.evaluate(() => ({
    reviewBar: document.querySelectorAll('.review-bar').length,
    composer: document.querySelectorAll('.composer').length,
  }));
  check('loading a saved conversation swaps the composer for a review bar', review.reviewBar === 1 && review.composer === 0);
  await shot('07-review');

  // A resumed conversation is a different transcript, so where the user had scrolled to in the last
  // one means nothing: it has to land on the newest message, not halfway up.
  await page.evaluate(() =>
    [...document.querySelectorAll('.review-bar .btn')].find((b) => b.textContent.trim() === 'Resume')?.click());
  const resumed = await until(
    page,
    `(() => {
       const t = document.querySelector('.transcript');
       return document.querySelectorAll('.composer').length === 1 &&
         t.scrollHeight - t.scrollTop - t.clientHeight < 30 ? { back: true } : null;
     })()`,
    3000,
  );
  check('resuming a conversation starts at the newest message', resumed !== null);

  // -------------------------------------------------- too-old engine fallback
  const old = await browser.newPage();
  old.setDefaultTimeout(6000);
  await old.setViewport({ width: 900, height: 700 });
  await old.evaluateOnNewDocument(() => {
    const real = CSS.supports.bind(CSS);
    CSS.supports = (...args) =>
      String(args[0]).includes('container-type') ? false : real(...args);
  });
  await old.goto(page_url, { waitUntil: 'domcontentloaded' });
  await wait(500);
  const gate = await old.evaluate(() => ({
    notice: document.querySelectorAll('.unsupported').length,
    panel: document.querySelectorAll('.panel').length,
    override: document.querySelectorAll('.unsupported .btn').length,
  }));
  check('an unsupported engine gets a notice, not a broken panel',
    gate.notice === 1 && gate.panel === 0 && gate.override === 1, JSON.stringify(gate));

  await old.click('.unsupported .btn');
  await wait(700);
  const overridden = await old.evaluate(() => ({
    notice: document.querySelectorAll('.unsupported').length,
    panel: document.querySelectorAll('.panel').length,
    turns: document.querySelectorAll('.turn').length,
  }));
  check('"show it anyway" starts the panel', overridden.notice === 0 && overridden.panel === 1 && overridden.turns > 0,
    JSON.stringify(overridden));
  await old.close();

  check('no css color-mix left in the shipped stylesheet',
    !(await page.evaluate(() => [...document.styleSheets]
      .flatMap((sheet) => { try { return [...sheet.cssRules]; } catch { return []; } })
      .some((rule) => rule.cssText.includes('color-mix')))));

  // --------------------------------------------------------- notices / status
  // Resume above already left review, so the composer is back.
  await page.evaluate(() => [...document.querySelectorAll('.header .icon-btn')][2].click());
  await wait(300);
  const placement = await page.evaluate(() => {
    const notice = document.querySelector('.notice');
    const header = document.querySelector('.header');
    const transcript = document.querySelector('.transcript');
    const composer = document.querySelector('.composer');
    if (!notice || !header || !transcript) return null;
    return {
      belowHeader: notice.getBoundingClientRect().top >= header.getBoundingClientRect().bottom,
      nearTop: notice.getBoundingClientRect().top < transcript.getBoundingClientRect().top + 60,
      hasComposer: composer !== null,
    };
  });
  check('a notice sits just under the header', placement !== null && placement.belowHeader && placement.nearTop,
    JSON.stringify(placement));

  const cleared = await until(page, `document.querySelectorAll('.notice').length === 0 ? { gone: true } : null`, 7000);
  check('a notice clears itself without being dismissed', cleared !== null);

  const settings = () => page.evaluate(() => [...document.querySelectorAll('.header .icon-btn')][2].click());
  await settings();
  await wait(1200);
  await settings();
  await wait(1200);
  await settings();
  const repeated = await page.evaluate(() => document.querySelectorAll('.notice').length);
  check('the same notice fired three times stays one toast', repeated === 1, `count ${repeated}`);
  // Past the point the first firing alone would have expired, so this only holds if a repeat restarts the clock.
  await wait(2000);
  const alive = await page.evaluate(() => document.querySelectorAll('.notice').length);
  check('a repeat restarts the countdown', alive === 1, `count ${alive}`);
  await until(page, `document.querySelectorAll('.notice').length === 0 ? { gone: true } : null`, 7000);

  await type('Build a parametric facade in Grasshopper');
  await page.keyboard.press('Enter');
  const strip = await until(
    page,
    `(() => {
       const s = document.querySelector('.status-strip');
       const t = document.querySelector('.transcript');
       return s ? { belowTranscript: s.getBoundingClientRect().top >= t.getBoundingClientRect().bottom - 1 } : null;
     })()`,
  );
  check('the status strip sits below the transcript', strip?.belowTranscript === true, JSON.stringify(strip));
  await page.click('.composer textarea');
  await page.keyboard.press('Escape');
  await wait(300);

  // -------------------------------------------------------- zoom / right click
  const zoomOf = () => page.evaluate(() => document.querySelector('.panel').style.zoom || '1');

  // Without a host there is nothing to draw a native menu, so the browser must keep its own.
  const browserMenuKept = await page.evaluate(() => {
    let prevented = null;
    const probe = (e) => { prevented = e.defaultPrevented; };
    window.addEventListener('contextmenu', probe);
    document.querySelector('.transcript').dispatchEvent(
      new MouseEvent('contextmenu', { bubbles: true, cancelable: true }),
    );
    window.removeEventListener('contextmenu', probe);
    return { prevented, inPageMenus: document.querySelectorAll('.ctx-menu').length };
  });
  check('with no host, right click leaves the browser menu alone',
    browserMenuKept.prevented === false && browserMenuKept.inPageMenus === 0, JSON.stringify(browserMenuKept));

  await page.keyboard.down(process.platform === 'darwin' ? 'Meta' : 'Control');
  await page.keyboard.press('Equal');
  await page.keyboard.up(process.platform === 'darwin' ? 'Meta' : 'Control');
  await wait(150);
  check('the keyboard shortcut zooms in', (await zoomOf()) === '1.1', await zoomOf());

  await page.keyboard.down(process.platform === 'darwin' ? 'Meta' : 'Control');
  await page.keyboard.press('Digit0');
  await page.keyboard.up(process.platform === 'darwin' ? 'Meta' : 'Control');
  await wait(150);
  check('the reset shortcut returns to 100%', (await zoomOf()) === '1', await zoomOf());

  const panelCentre = await page.evaluate(() => {
    const r = document.querySelector('.panel').getBoundingClientRect();
    return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 3) };
  });
  await page.mouse.move(panelCentre.x, panelCentre.y);
  await page.keyboard.down('Control');
  await page.mouse.wheel({ deltaY: -120 });
  await page.keyboard.up('Control');
  await wait(200);
  check('ctrl and the wheel zooms', (await zoomOf()) === '1.1', await zoomOf());
  await page.evaluate(() => { document.querySelector('.panel').style.zoom = '1'; });

  await page.click('.composer textarea');
  const box = await page.evaluate(() => {
    const r = document.querySelector('.composer textarea').getBoundingClientRect();
    return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
  });
  await page.mouse.click(box.x, box.y, { button: 'right' });
  await wait(200);
  check('a text field keeps its native menu so paste still works',
    (await page.evaluate(() => document.querySelectorAll('.ctx-menu').length)) === 0);

  // ------------------------------------------------- the C# contract, replayed
  // host-events.json is written by PanelContractTests in tests/Server.Tests, using the real
  // serialiser. Replaying it here is the only place the two languages are checked against each
  // other, so a protocol change on either side fails before it reaches Rhino.
  const contractPath = resolve(root, 'tests/host-events.json');
  const hostPage = resolve(root, 'dist/panel.host.html');
  if (!existsSync(contractPath) || !existsSync(hostPage)) {
    check('the C# contract sample is available', false, 'run `dotnet test tests/Server.Tests` and `npm run build`');
  } else {
    const events = JSON.parse(readFileSync(contractPath, 'utf8'));
    const host = await browser.newPage();
    host.setDefaultTimeout(6000);
    host.on('pageerror', (e) => consoleProblems.push(`[host pageerror] ${e.message}`));
    // Nothing serves /image/ here, so the contract sample's image is expected to 404 and fall back.
    host.on('console', (m) => {
      if (m.type() !== 'error') return;
      if (m.location()?.url?.includes('/image/')) return;
      consoleProblems.push(`[host] ${m.text().slice(0, 200)}`);
    });
    await host.setViewport({ width: 420, height: 900 });

    // Stand in for Eto's injected shim, which is what the panel talks to inside Rhino.
    await host.evaluateOnNewDocument(() => {
      // Both pages are file:// and share a localStorage, so the mock page's zoom would leak in.
      try { window.localStorage.clear(); } catch { /* opaque origin */ }
      window.__sent = [];
      window.eto = { postMessage: (message) => window.__sent.push(JSON.parse(message)) };
    });
    await host.goto(`file://${hostPage}`, { waitUntil: 'domcontentloaded' });
    await wait(400);

    const handshake = await host.evaluate(() => window.__sent.map((m) => m.type));
    check('the host build talks to Eto and announces itself', handshake.includes('ready'), JSON.stringify(handshake));
    check('the host build ships no mock host',
      (await host.evaluate(() => document.querySelectorAll('.devbar').length)) === 0);

    // Staged: the first batch leaves the turn mid-flight, so a running tool still spins and offers its chip.
    const settling = (event) =>
      event.type === 'turn.end' || (event.type === 'turn.tool.patch' && event.patch.status === 'unknown');
    await host.evaluate((batch) => { for (const event of batch) window.rhinoAI.receive(event); },
      events.filter((event) => !settling(event)));
    await wait(600);

    const rendered = await host.evaluate(() => ({
      agent: document.querySelector('.agent-chip .name')?.textContent,
      model: document.querySelector('.agent-chip .model')?.textContent,
      turns: document.querySelectorAll('.turn').length,
      prompt: document.querySelector('.msg-user')?.textContent,
      bold: document.querySelectorAll('.msg-agent strong').length,
      code: document.querySelectorAll('.md-code').length,
      tools: document.querySelectorAll('.tool').length,
      toolOk: document.querySelectorAll('.tool.ok').length,
      toolFailed: document.querySelectorAll('.tool.failed').length,
      titles: [...document.querySelectorAll('.tool .title')].map((n) => n.textContent),
      wires: [...document.querySelectorAll('.tool .wire')].map((n) => n.textContent),
      chips: [...document.querySelectorAll('.tool-chip')].map((n) => n.textContent),
      chipsOnRunning: document.querySelectorAll('.tool.running .tool-chip').length,
      chipsOnSettled: document.querySelectorAll('.tool:not(.running) .tool-chip').length,
      question: document.querySelectorAll('.ask .opts label').length,
      questionPages: document.querySelectorAll('.ask-page').length,
      questionSteps: document.querySelectorAll('.ask .steps i').length,
      footerTokens: [...document.querySelectorAll('.turn-foot')].map((n) => n.textContent).join(' '),
      images: document.querySelectorAll('.img-block').length,
      imageSrc: document.querySelector('.img-block img')?.getAttribute('src'),
      imageFrames: document.querySelectorAll('.img-block .img-frame:not([hidden])').length,
      imageName: document.querySelector('.img-block figcaption .name')?.textContent ?? '',
    }));

    check('C#-serialised events render a turn', rendered.turns === 1 && rendered.prompt?.includes('Facade'), JSON.stringify(rendered));
    check('the agent list arrives', rendered.agent === 'Claude' && rendered.model === 'Opus (latest)', JSON.stringify(rendered));
    check('streamed markdown and code render', rendered.bold >= 1 && rendered.code === 1, JSON.stringify(rendered));
    check('a tool call and its folded-in result render as one settled card',
      rendered.tools === 4 && rendered.toolOk === 1, JSON.stringify(rendered));
    check('a running run_command offers a cancel chip and a settled call offers none',
      rendered.chips.length === 1 && rendered.chips[0] === 'Cancel'
      && rendered.chipsOnRunning === 1 && rendered.chipsOnSettled === 0, JSON.stringify(rendered));
    check('a result the agent flagged as an error renders as a failed card',
      rendered.toolFailed === 1 && rendered.titles.includes('python failed'), JSON.stringify(rendered));
    check('a C#-serialised image lands as a block pointing at the host route',
      rendered.images === 1 && rendered.imageSrc === '/image/a3f1c09e42b7d5e8f6019c3b', JSON.stringify(rendered));
    check('an image the host cannot serve drops the picture and keeps its caption',
      rendered.imageFrames === 0 && rendered.imageName.length > 0, JSON.stringify(rendered));
    check('a uuid filename is labelled rather than shown',
      rendered.imageName === 'Generated image', JSON.stringify(rendered));
    check('the mcp__rhino__ prefix never reaches the panel',
      !JSON.stringify(rendered).includes('mcp__'), JSON.stringify(rendered));
    check('a namespaced tool gets its real phrase',
      rendered.titles.includes('listed objects'), JSON.stringify(rendered.titles));
    check('the wire name shows only when it adds something',
      rendered.wires.length === 3 && !rendered.wires.includes('probe_intersection'), JSON.stringify(rendered.wires));
    check('the questions posed by the feed open one paged card',
      rendered.questionPages === 1 && rendered.questionSteps === 2 && rendered.question === 2, JSON.stringify(rendered));
    check('per-turn tokens land on the turn, not the top bar',
      rendered.footerTokens.includes('14k tok') && !rendered.footerTokens.includes('$'),
      JSON.stringify(rendered.footerTokens));
    check('the top bar carries no token or cost readout',
      (await host.evaluate(() => document.querySelectorAll('.header .usage').length)) === 0);
    check('no cost is shown anywhere',
      (await host.evaluate(() => !document.body.textContent.includes('$0.'))) === true);

    await host.evaluate((batch) => { for (const event of batch) window.rhinoAI.receive(event); },
      events.filter(settling));
    const ended = await host.evaluate(() => ({
      spinners: document.querySelectorAll('.tool .spinner').length,
      running: document.querySelectorAll('.tool.running').length,
      chips: document.querySelectorAll('.tool-chip').length,
      unknown: document.querySelectorAll('.tool.unknown').length,
      ok: document.querySelectorAll('.tool.ok').length,
      failed: document.querySelectorAll('.tool.failed').length,
      dashed: getComputedStyle(document.querySelector('.tool.unknown')).borderStyle,
    }));
    check('a call the turn ended without a result stops, without a chip and without claiming success',
      ended.spinners === 0 && ended.running === 0 && ended.chips === 0
      && ended.unknown === 2 && ended.ok === 1 && ended.failed === 1 && ended.dashed === 'dashed',
      JSON.stringify(ended));

    // Dispatched rather than clicked: the fixture's questions leave a modal overlay over the transcript.
    await host.evaluate(() => document.querySelector('.tool.unknown .tool-toggle').click());
    await wait(150);
    const note = await host.evaluate(() => document.querySelector('.tool.unknown .tool-note')?.textContent ?? '');
    check('an unknown call says as much when opened', note.includes('may or may not have run'), note);

    // Switching Rhino's theme sends a second theme event. The panel has to restyle from it, both
    // the host-supplied tokens and the scheme attribute that drives everything the host does not
    // send (semantic and syntax colours). The attribute is set by an effect, so each event needs a
    // turn of the microtask queue before it can be read back.
    const readTheme = () =>
      host.evaluate(() => ({
        scheme: document.documentElement.dataset.scheme,
        // The transcript is transparent and shows the body's ground.
        bg: getComputedStyle(document.body).backgroundColor,
        chrome: getComputedStyle(document.querySelector('.header')).backgroundColor,
      }));

    await host.evaluate(() =>
      window.rhinoAI.receive({
        type: 'theme',
        scheme: 'light',
        tokens: { bg: '#ffffff', control: '#ebebed', text: '#111111' },
      }),
    );
    await wait(120);
    const lightTheme = await readTheme();

    await host.evaluate(() =>
      window.rhinoAI.receive({
        type: 'theme',
        scheme: 'dark',
        tokens: { bg: '#141417', control: '#1c1c21', text: '#eeeeee' },
      }),
    );
    await wait(120);
    const darkTheme = await readTheme();

    check('a second theme event restyles the panel',
      lightTheme.bg === 'rgb(255, 255, 255)' && darkTheme.bg === 'rgb(20, 20, 23)',
      JSON.stringify({ lightTheme, darkTheme }));
    check('the chrome and the content restyle independently',
      darkTheme.chrome === 'rgb(28, 28, 33)' && darkTheme.chrome !== darkTheme.bg,
      JSON.stringify(darkTheme));
    check('the scheme attribute follows, so unsent tokens switch too',
      lightTheme.scheme === 'light' && darkTheme.scheme === 'dark',
      JSON.stringify({ light: lightTheme.scheme, dark: darkTheme.scheme }));

    // Without any host tokens the stylesheet has to carry a complete theme on its own, or a page
    // that has not been sent one (a fresh load, a suppressed send) renders half in each theme.
    const stylesheetThemes = await host.evaluate(() => {
      const names = ['--bg', '--control', '--control-hover', '--field', '--text', '--link',
                     '--selection', '--selection-text', '--rule', '--surface', '--border', '--shadow'];
      const root = document.documentElement;
      const saved = names.map((n) => [n, root.style.getPropertyValue(n)]);
      for (const [n] of saved) root.style.removeProperty(n);

      const read = () => Object.fromEntries(
        names.map((n) => [n, getComputedStyle(root).getPropertyValue(n).trim()]));

      root.dataset.scheme = 'light';
      const light = read();
      root.dataset.scheme = 'dark';
      const dark = read();

      for (const [n, v] of saved) if (v) root.style.setProperty(n, v);
      return { light, dark, missing: names.filter((n) => !light[n] || !dark[n]),
               same: names.filter((n) => light[n] === dark[n]) };
    });
    check('the stylesheet defines every theme token in both schemes',
      stylesheetThemes.missing.length === 0, JSON.stringify(stylesheetThemes.missing));
    check('every theme token actually changes between the schemes',
      stylesheetThemes.same.length === 0, JSON.stringify(stylesheetThemes.same));

    // A host that re-announces what it already sent must not double the transcript. This is the
    // receiver half of the guard; the sender half is ConversationFeed keeping its high-water marks.
    const beforeReplay = await host.evaluate(() => ({
      turns: document.querySelectorAll('.turn').length,
      tools: document.querySelectorAll('.tool').length,
      users: document.querySelectorAll('.msg-user').length,
    }));
    await host.evaluate((batch) => { for (const event of batch) window.rhinoAI.receive(event); }, events.filter((e) => e.type.startsWith('turn.')));
    await wait(400);
    const afterReplay = await host.evaluate(() => ({
      turns: document.querySelectorAll('.turn').length,
      tools: document.querySelectorAll('.tool').length,
      users: document.querySelectorAll('.msg-user').length,
    }));
    check('re-announced turns and tool calls do not duplicate rows',
      JSON.stringify(beforeReplay) === JSON.stringify(afterReplay),
      `${JSON.stringify(beforeReplay)} -> ${JSON.stringify(afterReplay)}`);

    // Right click is the host's job now, so the panel must ask rather than draw.
    await host.evaluate(() => {
      window.__sent.length = 0;
      document.querySelector('.transcript').dispatchEvent(
        new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 120, clientY: 260 }),
      );
    });
    await wait(150);
    const menuRequest = await host.evaluate(() => window.__sent.find((m) => m.type === 'menu.open'));
    check('right click asks the host for a native menu',
      menuRequest !== undefined && menuRequest.x === 120 && menuRequest.y === 260, JSON.stringify(menuRequest));
    check('the request carries what the menu items need',
      menuRequest?.zoomLabel === '100%' && menuRequest.canZoomIn === true && menuRequest.canResetZoom === false,
      JSON.stringify(menuRequest));
    check('no in-page menu is drawn',
      (await host.evaluate(() => document.querySelectorAll('.ctx-menu').length)) === 0);

    // A text field keeps the native field menu, which is the only route to Paste.
    await host.evaluate(() => {
      window.__sent.length = 0;
      document.querySelector('.composer textarea').dispatchEvent(
        new MouseEvent('contextmenu', { bubbles: true, cancelable: true }),
      );
    });
    await wait(120);
    check('a text field is left to the native field menu',
      (await host.evaluate(() => window.__sent.some((m) => m.type === 'menu.open'))) === false);

    await host.evaluate(() => {
      window.__sent.length = 0;
      document.querySelector('.header').dispatchEvent(
        new MouseEvent('contextmenu', { bubbles: true, cancelable: true }),
      );
    });
    await wait(120);
    check('the header gets no zoom menu',
      (await host.evaluate(() => window.__sent.some((m) => m.type === 'menu.open'))) === false);

    // The menu reports an intent; the panel owns the ladder.
    await host.evaluate(() => window.rhinoAI.receive({ type: 'zoom', action: 'in' }));
    await wait(150);
    check('a zoom event from the host moves the panel one rung',
      (await host.evaluate(() => document.querySelector('.panel').style.zoom)) === '1.1',
      await host.evaluate(() => document.querySelector('.panel').style.zoom));

    // Answering has to travel back in the shape the C# deserialiser accepts: one submit carrying
    // every question posed, even though they were answered a page at a time.
    await host.evaluate(() => document.querySelector('.ask .opts label').click());
    await wait(150);
    await host.evaluate(() => document.querySelector('.ask .btn.primary').click());
    await wait(300);
    await host.evaluate(() => document.querySelector('.ask .synth label').click());
    await wait(150);
    await host.evaluate(() => document.querySelector('.ask .btn.primary').click());
    await wait(200);
    const answered = await host.evaluate(() => window.__sent.find((m) => m.type === 'question.answer'));
    check('one submit answers every question in the shape C# parses',
      answered?.items?.length === 2
      && answered.items[0].answers[0] === 'Yes'
      && answered.items[1].answers[0] === "I don't know"
      && answered.items.every((i) => typeof i.id === 'string'), JSON.stringify(answered));

    // ------------- the paper clip: a WKWebView has no open panel, so the host picks and answers with attachments.add
    await host.evaluate(() => {
      window.__sent.length = 0;
      document.querySelector('.composer-actions button[title="Attach a file"]').click();
    });
    await wait(120);
    check('the paper clip asks the host to open a file dialog',
      await host.evaluate(() => window.__sent.some((m) => m.type === 'attachments.pick')),
      await host.evaluate(() => JSON.stringify(window.__sent.map((m) => m.type))));

    const picked = {
      id: 'host-1',
      kind: 'image',
      name: 'plan.png',
      mediaType: 'image/png',
      bytes: 68,
      dataUrl: 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==',
    };
    await host.evaluate((attachment) => {
      window.__sent.length = 0;
      window.rhinoAI.receive({ type: 'attachments.add', attachments: [attachment] });
    }, picked);
    await wait(200);
    const tile = await host.evaluate(() => ({
      tiles: document.querySelectorAll('.composer .attach').length,
      thumbnails: document.querySelectorAll('.composer .attach img').length,
      name: document.querySelector('.composer .attach .meta b')?.textContent,
    }));
    check('a file the host picked lands in the composer with its thumbnail',
      tile.tiles === 1 && tile.thumbnails === 1 && tile.name === 'plan.png', JSON.stringify(tile));

    await host.evaluate(() => {
      const field = document.querySelector('.composer textarea');
      field.value = 'what is this';
      field.dispatchEvent(new Event('input', { bubbles: true }));
      field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    });
    await wait(200);
    const sentPrompt = await host.evaluate(() => window.__sent.find((m) => m.type === 'prompt'));
    check('the prompt carries the attachment bytes the host has to decode',
      sentPrompt?.request?.attachments?.length === 1
      && sentPrompt.request.attachments[0].dataUrl === picked.dataUrl
      && sentPrompt.request.attachments[0].kind === 'image', JSON.stringify(sentPrompt?.request?.attachments));
    check('a sent prompt clears the composer of its attachments',
      (await host.evaluate(() => document.querySelectorAll('.composer .attach').length)) === 0);

    await host.evaluate(() => window.rhinoAI.receive({ type: 'conversation.mode', mode: 'ended', resumable: false }));
    await wait(200);
    const lost = await host.evaluate(() => ({
      bar: document.querySelectorAll('.ended-bar').length,
      composer: document.querySelectorAll('.composer').length,
    }));
    check('a lost session swaps the composer for the ended bar', lost.bar === 1 && lost.composer === 0, JSON.stringify(lost));
    await host.evaluate(() => document.querySelector('.ended-bar .btn.primary').click());
    check('the ended bar starts a new conversation',
      await host.evaluate(() => window.__sent.some((m) => m.type === 'conversation.new')));

    // ------------------------------------------------- resume, the way Rhino replays it
    // ConversationFeed.Replay posts an empty snapshot and then the turns one event at a time, each
    // its own ExecuteScriptAsync, and every agent message renders its markdown a frame later. So
    // the transcript is still growing long after the snapshot lands: a resume that scrolls once
    // stops halfway up. Fed here the same way, with the panel left scrolled up beforehand.
    const line = 'The facade layer holds 148 surfaces, most of them planar panels on the south elevation. ';
    const replay = (session, count) => {
      const out = [{ type: 'conversation', snapshot: { sessionId: session, agent: 'claude', docTitle: 'tower-study.3dm', startedAt: '2026-01-01T09:00:00.0000000+00:00', turns: [], mode: 'live', resumable: true } }];
      for (let i = 0; i < count; i++) {
        const id = `${session}-turn-${i}`;
        out.push({ type: 'turn.begin', turn: { id, prompt: `Question ${i}`, attachments: [], context: [], startedAt: '2026-01-01T09:00:00.0000000+00:00', status: 'running', blocks: [], plan: [], undoable: true } });
        out.push({ type: 'turn.text', turnId: id, blockId: `${id}-b1`, delta: line.repeat(3) });
        out.push({ type: 'turn.end', turnId: id, status: 'ok' });
      }
      return out;
    };
    const post = async (batch) => {
      for (const event of batch) {
        await host.evaluate((e) => window.rhinoAI.receive(e), event);
        await wait(20);
      }
    };
    const tail = () => host.evaluate(() => {
      const t = document.querySelector('.transcript');
      return { gap: Math.round(t.scrollHeight - t.scrollTop - t.clientHeight), turns: document.querySelectorAll('.turn').length };
    });

    await post(replay('sess-a', 8));
    await wait(1600);
    await host.evaluate(() => document.querySelector('.transcript').scrollTo({ top: 0 }));
    await wait(200);
    await post(replay('sess-b', 8));
    await wait(1600);
    const landed = await tail();
    check('a staged replay lands on the newest message, not partway up',
      landed.turns === 8 && landed.gap < 30, JSON.stringify(landed));

    // The counterpart: a replay must not fight the user reading back through it.
    const reading = replay('sess-c', 8);
    await post(reading.slice(0, 12));
    const seat = await host.evaluate(() => {
      const r = document.querySelector('.transcript').getBoundingClientRect();
      return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
    });
    await host.mouse.move(seat.x, seat.y);
    await host.mouse.wheel({ deltaY: -4000 });
    await post(reading.slice(12));
    await wait(1600);
    const readingBack = await tail();
    check('a gesture during a replay keeps the user where they scrolled to',
      readingBack.gap > 200, JSON.stringify(readingBack));

    await host.close();
  }

  check('no console errors or crashes', consoleProblems.length === 0, consoleProblems.join(' | '));
} finally {
  await browser.close();
}

console.log(`\n${failures.length === 0 ? 'verify: all checks passed' : `verify: ${failures.length} failed`}`);
process.exit(failures.length === 0 ? 0 : 1);
