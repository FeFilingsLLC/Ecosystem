/* The Project Board — the UI is a client of the same API the agents use, so there is one write path
 * and no divergence between what a person sees and what a caller can do.
 *
 * Two habits worth keeping here:
 *   * a refusal from the API is SHOWN, verbatim — the rules name what is in the way ("column [Doing]
 *     still holds 2 cards: …"), and that sentence is the most useful thing on the screen;
 *   * element.textContent everywhere, never innerHTML with a value from the board. A card's title is
 *     written by an agent, and an agent's text is not markup.
 */

const API = '/api/v1';

const state = {
  token: localStorage.getItem('board-token') || '',
  boards: [], board: null,
  columns: [], cards: [], categories: [],
  /* ⚠️ Agent ids are PER ENGINE, so the roster is a map keyed by engine id — one flat list is the bug
     this feature exists to fix (two engines' `software-1` are different agents). */
  engines: [],
  rosters: new Map(),
  allowed: new Map(),
  showArchived: false,
  card: null,
  cardCategoryMap: new Map(),
  draggingCard: null,
  draggingColumn: null,
  editingEngine: null,
};

/* ---- plumbing ---------------------------------------------------------------------------------- */

const $ = (id) => document.getElementById(id);

function el(tag, props = {}, ...children) {
  // ⚠️ `props = {}` only covers UNDEFINED. A caller passing null threw
  // "Cannot convert undefined or null to object" out of Object.entries — which surfaced as a toast
  // saying the BOARD could not be reached, when the board was fine and one element had no attributes.
  props = props || {};

  const node = document.createElement(tag);

  for (const [key, value] of Object.entries(props)) {
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (value === true) node.setAttribute(key, '');
    else if (value !== false && value != null) node.setAttribute(key, value);
  }

  for (const child of children.flat()) {
    if (child != null) node.append(child);
  }

  return node;
}

function toast(message, bad) {
  const node = el('div', { class: 'toast' + (bad ? ' bad' : ''), text: message });
  $('toasts').append(node);
  setTimeout(() => node.remove(), bad ? 9000 : 4000);
}

async function api(method, path, body, options = {}) {
  const headers = { 'X-Board-Actor': options.actor || 'board-ui' };

  if (state.token) headers.Authorization = 'Bearer ' + state.token;

  /* ⚠️ EVERY MUTATION CARRIES THE GUARD, body or not. Tying it to `body !== undefined` meant a
     POST with no payload — Stop a burn, and anything else that just says "do it" — went out without
     X-Board-Request and was refused by the service as a CSRF risk. The guard is not a formality and
     must not depend on whether this particular call happens to have a body. */
  const mutating = method !== 'GET' && method !== 'HEAD';

  if (mutating) {
    headers['Content-Type'] = 'application/json';
    headers['X-Board-Request'] = '1';
  }

  if (options.match !== undefined) headers['If-Match'] = String(options.match);
  if (options.idempotency) headers['Idempotency-Key'] = options.idempotency;

  const response = await fetch(API + path, {
    method,
    headers,
    body: mutating ? JSON.stringify(body === undefined ? {} : body) : undefined,
  });

  const text = await response.text();
  const data = text ? JSON.parse(text) : null;

  if (!response.ok) {
    if (response.status === 401) lock('The token was refused.');
    throw new Error((data && data.error) || response.statusText || ('HTTP ' + response.status));
  }

  return data;
}

function lock(said) {
  state.token = '';
  localStorage.removeItem('board-token');
  $('toolbar').hidden = true;
  $('board').replaceChildren();
  $('placeholder').hidden = true;
  $('unlock').hidden = false;
  $('unlock').querySelector('input').value = '';
  $('unlock').querySelector('input').focus();
  if (said) toast(said, true);
}

/* ---- boards ------------------------------------------------------------------------------------ */

async function loadBoards() {
  state.boards = await api('GET', '/boards?includeArchived=' + state.showArchived);

  if (!state.board || !state.boards.some((b) => b.id === state.board.id)) {
    state.board = state.boards.find((b) => !b.archivedAt) || state.boards[0] || null;
  } else {
    state.board = state.boards.find((b) => b.id === state.board.id);
  }

  renderBoards();
  await loadBoard();
}

function renderBoards() {
  const nav = $('boards');
  nav.replaceChildren();

  for (const board of state.boards) {
    nav.append(el('button', {
      class: 'tab' + (board.archivedAt ? ' archived' : ''),
      'aria-current': state.board && board.id === state.board.id ? 'true' : 'false',
      text: board.name,
      onclick: () => { state.board = board; renderBoards(); loadBoard(); },
    }));
  }
}

async function loadBoard() {
  const board = state.board;

  if (!board) {
    $('toolbar').hidden = true;
    $('board').replaceChildren();
    $('placeholder').hidden = false;
    $('placeholder').textContent = 'No board yet. Make one, and the columns follow.';
    return;
  }

  const query = '?includeArchived=' + state.showArchived;

  [state.columns, state.cards, state.categories] = await Promise.all([
    api('GET', `/boards/${board.slug}/columns${query}`),
    api('GET', `/boards/${board.slug}/cards${query}`),
    api('GET', `/boards/${board.slug}/categories${query}`),
  ]);

  const categoryMap = await api('GET', `/boards/${board.slug}/card-categories`);
  state.cardCategoryMap = new Map(Object.entries(categoryMap).map(([id, ids]) => [Number(id), ids]));

  await loadEngines();

  $('toolbar').hidden = false;
  $('placeholder').hidden = true;
  $('board-title').textContent = board.name;
  $('archive-board').hidden = !!board.archivedAt;
  $('restore-board').hidden = !board.archivedAt;

  renderBoard();
}

/* ---- engines and the agents they have ----------------------------------------------------------
 * A board may call several engines. A card names one; its agent is chosen from THAT engine's roster and
 * from this board's allow-list for it. Both are fetched per engine and cached — the pickers re-render on
 * every keystroke otherwise.
 * ------------------------------------------------------------------------------------------------ */

async function loadEngines() {
  state.engines = await api('GET', '/engines');
  return state.engines;
}

/** The roster of one engine: { available, agents }. Unavailable is a state, not an empty list. */
async function rosterFor(engineId) {
  const key = engineId || 'default';

  if (!state.rosters.has(key)) {
    try {
      const reply = await api('GET', '/agents?engine=' + encodeURIComponent(key));
      state.rosters.set(key, { available: reply.available === true, agents: reply.agents || [] });
    } catch (error) {
      state.rosters.set(key, { available: false, agents: [], error: error.message });
    }
  }

  return state.rosters.get(key);
}

/** This board's allow-list for one engine. Empty means "any agent the engine has". */
async function allowedFor(engineId) {
  const key = engineId || 'default';

  if (!state.allowed.has(key)) {
    try {
      const rows = await api('GET', `/boards/${state.board.slug}/agents`);
      for (const row of rows) state.allowed.set(row.engine, row.agents || []);
    } catch {
      // A board whose list cannot be read is shown unrestricted; the server still enforces it.
      if (!state.allowed.has(key)) state.allowed.set(key, []);
    }
  }

  return state.allowed.get(key) || [];
}

/** What the agent picker may offer for one engine: its roster, minus anything this board excludes. */
async function assignableFor(engineId) {
  const [roster, allowed] = await Promise.all([rosterFor(engineId), allowedFor(engineId)]);

  const agents = allowed.length === 0
    ? roster.agents
    : roster.agents.filter((agent) => allowed.includes(agent));

  return { available: roster.available, agents };
}

function renderCardEngines(selected) {
  const select = $('card-engine');
  select.replaceChildren();

  const engines = state.engines.length ? state.engines : [{ id: 'default', label: 'this engine', enabled: true }];

  for (const engine of engines) {
    if (!engine.enabled && engine.id !== selected) continue;

    select.append(el('option', { value: engine.id, text: engine.label + ' — ' + engine.endpoint }));
  }

  select.value = selected || 'default';

  if (!select.value && select.options.length) select.selectedIndex = 0;
}

function renderAgentSelect(current, engineId) {
  const select = $('card-agent');
  const note = $('agent-note');
  const cache = assignableCache[engineId || 'default'] || { available: false, agents: [] };

  select.replaceChildren();
  select.append(el('option', { value: '', text: '— nobody yet —' }));

  for (const agent of cache.agents) {
    select.append(el('option', { value: agent, text: agent }));
  }

  if (current && !cache.agents.includes(current)) {
    // Keep a saved assignment visible even when the roster or the allow-list no longer offers it: an
    // option that silently disappears is how a card gets re-assigned by accident.
    select.append(el('option', { value: current, text: current + ' (not offered here now)' }));
  }

  select.value = current || '';
  select.disabled = cache.available !== true;

  if (cache.available !== true) {
    note.textContent = 'This engine could not be asked, so an assignment cannot be checked — it will be refused until it can.';
  } else if (cache.agents.length === 0) {
    note.textContent = 'No agent is offered here — the engine has none, or this board may not assign them (see Agents).';
  } else {
    note.textContent = cache.agents.length + ' agent(s) offered on this engine.';
  }
}

/* Filled by refreshCardAgents, keyed by engine id, so a re-render does not await. */
const assignableCache = {};

function renderBoard() {
  const board = $('board');
  board.replaceChildren();

  for (const column of state.columns) {
    board.append(renderColumn(column));
  }

  if (state.columns.length === 0) {
    board.append(el('p', { class: 'placeholder', text: 'This board has no columns yet. Add one.' }));
  }
}

function renderColumn(column) {
  const cards = state.cards.filter((c) => c.columnId === column.id);
  const live = cards.filter((c) => !c.archivedAt);

  const head = el('div', {
    class: 'column-head',
    draggable: 'true',
    ondragstart: (event) => { state.draggingColumn = column; event.dataTransfer.effectAllowed = 'move'; },
    ondragend: () => { state.draggingColumn = null; },
  },
    el('h3', { text: column.name }),
    el('span', { class: 'count', text: live.length + ' card' + (live.length === 1 ? '' : 's') }),
    column.archivedAt
      ? el('button', { text: 'restore', onclick: (e) => { e.stopPropagation(); act(() => api('POST', `/columns/${column.id}/restore`, {}, { match: column.version })); } })
      : [
          el('button', { text: 'rename', onclick: async (e) => {
            e.stopPropagation();
            const name = await askText('Rename column', 'Name', column.name);
            if (name) act(() => api('PATCH', `/columns/${column.id}`, { name }, { match: column.version }));
          } }),
          el('button', { text: 'remove', onclick: (e) => { e.stopPropagation(); act(() => api('POST', `/columns/${column.id}/archive`, {}, { match: column.version })); } }),
        ],
  );

  const list = el('div', { class: 'cards' });

  for (const card of cards) {
    list.append(renderCard(card, column, cards));
  }

  const columnNode = el('section', { class: 'column' }, head, list);

  if (!column.archivedAt) {
    columnNode.append(renderAddCard(column));
  }

  // Dropping a card into the column body, and dragging a column over another to reorder. These are
  // attached ALWAYS: a render happens before any drag starts, so a handler that only existed while a
  // drag was in flight would never be there when the drop arrives.
  columnNode.addEventListener('dragover', (event) => {
    if (!state.draggingCard) return;
    event.preventDefault();
    columnNode.classList.add('drag-over');
  });
  columnNode.addEventListener('dragleave', () => columnNode.classList.remove('drag-over'));
  columnNode.addEventListener('drop', async (event) => {
    event.preventDefault();
    columnNode.classList.remove('drag-over');

    if (state.draggingCard) {
      const card = state.draggingCard;
      state.draggingCard = null;
      if (card.columnId === column.id) return;

      await act(() => api('POST', `/cards/${card.id}/move`, { columnId: column.id, position: 0 }, { match: card.version }));
      return;
    }

    if (state.draggingColumn && state.draggingColumn.id !== column.id) {
      const moved = state.draggingColumn;
      state.draggingColumn = null;
      const index = state.columns.findIndex((c) => c.id === column.id);

      await act(() => api('POST', `/columns/${moved.id}/move`, { position: index }, { match: moved.version }));
    }
  });

  return columnNode;
}

function renderCard(card, column, siblings) {
  const meta = [];

  if (card.dueDate) {
    const overdue = !card.archivedAt && card.dueDate < new Date().toISOString().slice(0, 10);
    meta.push(el('span', { class: 'due' + (overdue ? ' warn' : '') },
      el('span', { class: 'mark due' }),
      el('span', { text: 'due ' + card.dueDate })));
  }

  if (card.assignedAgentId) {
    meta.push(el('span', { class: 'agent', text: card.assignedAgentId }));
  }

  for (const id of categoriesOfCard(card)) {
    const category = state.categories.find((c) => c.id === id);
    if (category) {
      meta.push(el('span', { class: 'chip', style: 'background:' + (category.colour || '#8a8579') },
        el('span', { class: 'mark tag' }),
        el('span', { text: category.name })));
    }
  }

  if (card.tier) {
    meta.push(el('span', { class: 'tier' + (card.tier === 'design' ? ' warn' : ''), text: card.tier }));
  }

  if (card.archivedAt) meta.push(el('span', { class: 'tracked', text: 'archived' }));

  return el('article', {
    class: 'card' + (card.dueDate && !card.archivedAt && card.dueDate < new Date().toISOString().slice(0, 10) ? ' overdue' : ''),
    draggable: 'true',
    tabindex: '0',
    ondragstart: () => { state.draggingCard = card; },
    ondragend: () => { state.draggingCard = null; },
    onclick: () => openCard(card.id),
    onkeydown: (event) => { if (event.key === 'Enter') openCard(card.id); },
  },
    // ⚠️ The NUMBER belongs on the card. Agents talk about cards by id ("split into #14, #15, #16"),
    // so a board that does not show it makes every note that mentions one a lookup.
    el('h4', {},
      el('span', { class: 'card-id', text: '#' + card.id }),
      el('span', { class: 'card-title', text: card.title })),
    meta.length ? el('div', { class: 'meta' }, meta) : null,
    card.archivedAt ? null : cardActions(card, column, siblings),
  );
}

/* ---- a card's own buttons -------------------------------------------------------------------------
   ⚠️ Two groups, not one run of six controls: MOVE (where the card sits) and CARD (what happens to it).
   Every handler stops propagation — the article opens the card on click, so without this a press on
   "archive" also opens the sheet it is about to make stale. Dragging still works; these are for the
   times a person is on a tablet, where a drag is a gamble. */
function cardActions(card, column, siblings) {
  const live = siblings.filter((c) => !c.archivedAt);
  const index = live.findIndex((c) => c.id === card.id);
  const columnIndex = state.columns.findIndex((c) => c.id === column.id);

  const move = (columnId, position) => (event) => {
    event.stopPropagation();
    act(() => api('POST', `/cards/${card.id}/move`, { columnId, position }, { match: card.version }));
  };

  const up = live[index - 1];
  const down = live[index + 1];

  const buttons = (attrs) => el('button', attrs);

  return el('div', { class: 'card-actions' },
    el('div', { class: 'group' },
      el('span', { class: 'g-label', text: 'move' }),
      buttons({ disabled: !up, title: 'Move up within this column', text: 'Move up',
                onclick: up ? move(column.id, Math.max(0, up.position - 1)) : null }),
      buttons({ disabled: !down, title: 'Move down within this column', text: 'Move down',
                onclick: down ? move(column.id, down.position + 1) : null }),
      buttons({ disabled: columnIndex <= 0, title: 'Move to the previous column', text: 'Previous column',
                onclick: columnIndex > 0 ? move(state.columns[columnIndex - 1].id, 0) : null }),
      buttons({ disabled: columnIndex < 0 || columnIndex >= state.columns.length - 1,
                title: 'Move to the next column', text: 'Next column',
                onclick: columnIndex < state.columns.length - 1 ? move(state.columns[columnIndex + 1].id, 0) : null })),
    el('div', { class: 'group' },
      el('span', { class: 'g-label', text: 'card' }),
      buttons({ title: 'Archive this card — reversible', text: 'archive',
                onclick: (event) => { event.stopPropagation(); act(() => api('POST', `/cards/${card.id}/archive`, {}, { match: card.version })); } }),
      buttons({ title: 'Delete this card permanently, with its notes, links and attachments', text: 'delete',
                onclick: (event) => deleteCardPermanently(card, event) })));
}

/* Deleting from the board takes the same typed confirmation the sheet asks for: the number, typed back. */
async function deleteCardPermanently(card, event) {
  if (event) event.stopPropagation();

  const typed = await askText('Delete card #' + card.id + '?',
    'Type ' + card.id + ' to confirm: it is removed permanently, with its notes, links and attachments', '');
  if (typed === null || typed.trim() !== String(card.id)) return;

  try {
    await api('DELETE', `/cards/${card.id}?confirm=${card.id}`);
  } catch (error) {
    toast(error.message, true);
    return;
  }

  await loadBoard();
}

/* Category ids come from one board-wide map — the card list does not carry them (they live in their own
   table), and a request per card just to draw a label would be absurd. Refreshed with the board, and
   updated when a card is opened. */
const categoriesOfCard = (card) => state.cardCategoryMap.get(card.id) || [];

function renderAddCard(column) {
  const area = el('div', { class: 'add-card', text: 'Write a card here' });

  area.addEventListener('click', () => {
    if (area.dataset.open) return;
    area.dataset.open = '1';
    area.replaceChildren();

    const input = el('input', { placeholder: 'what needs doing?' });
    const save = el('button', { class: 'btn', text: 'Add' });
    const form = el('form', { class: 'new-card-form' }, input, el('div', { class: 'row' }, save));

    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      const title = input.value.trim();
      if (!title) { area.replaceChildren(); delete area.dataset.open; area.textContent = 'Write a card here'; return; }

      // An idempotency key on the create: if the same click somehow posts twice, it is still one card.
      await act(() => api('POST', `/boards/${state.board.slug}/cards`,
        { columnId: column.id, title, description: '', dueDate: null, assignedAgentId: null, categoryIds: null },
        { idempotency: 'ui-' + Date.now() + '-' + Math.random().toString(36).slice(2, 8) }));

      area.replaceChildren();
      delete area.dataset.open;
      area.textContent = 'Write a card here';
    });

    area.append(form);
    input.focus();
  });

  return area;
}

/* ---- the card editor ----------------------------------------------------------------------------- */

async function openCard(id) {
  let view;
  try {
    view = await api('GET', `/cards/${id}`);
  } catch (error) {
    toast(error.message, true);
    return;
  }

  const card = view.card;
  state.card = card;
  state.cardLinks = view.links;
  state.cardCategoryMap.set(card.id, view.categoryIds);

  $('card-heading').textContent = '#' + card.id + ' — ' + card.title;
  $('card-title').value = card.title;
  $('card-description').value = card.description || '';
  $('card-due').value = card.dueDate || '';
  $('card-tier').value = card.tier || '';

  const engineId = card.engineId || 'default';

  renderCardEngines(engineId);
  await refreshCardAgents(engineId);
  renderAgentSelect(card.assignedAgentId, engineId);
  renderCardCategories(view.categoryIds);
  renderLinks(view.links);
  renderAttachments(view.attachments);
  $('card-error').hidden = true;
  $('card-archive').hidden = !!card.archivedAt;
  $('card-restore').hidden = !card.archivedAt;

  const assignable = assignableCache[engineId] || { available: false };
  const canLaunch = assignable.available === true;
  $('card-launch').disabled = !canLaunch;
  $('card-plan').disabled = !canLaunch;

  const last = view.events[view.events.length - 1];
  $('card-meta').textContent =
    `version ${card.version} · ${view.events.length} event(s) in the audit · last: ${last ? last.action + ' by ' + last.actor : 'none'}`;

  $('card-dialog').showModal();
}

/** Fetch (once) what this card's engine offers THIS board, so the picker can render synchronously. */
async function refreshCardAgents(engineId) {
  const key = engineId || 'default';

  assignableCache[key] = await assignableFor(key);

  return assignableCache[key];
}

/** Start an agent thread on the engine from this card. `work` does the card; `plan` breaks a
    high-level goal into Backlog cards. The API returns as soon as the engine names the thread. */
async function launchCard(mode) {
  // ⚠️ Save the form first: the server launches on the card's SAVED engine, so an engine or agent
  // changed in this dialog and not saved would run something other than what is on screen.
  const saved = await saveCard({ keepOpen: true });

  if (!saved) return;

  const agent = $('card-agent').value || null;

  try {
    const result = await api('POST', `/cards/${saved.id}/launch`, { mode, agentId: agent });
    toast(`Launched ${result.agent} — thread ${result.threadId}`);
    await openCard(saved.id);
  } catch (error) {
    $('card-error').textContent = error.message;
    $('card-error').hidden = false;
  }
}

function renderCardCategories(selected) {
  const box = $('card-categories');
  box.replaceChildren();

  if (state.categories.length === 0) {
    box.append(el('span', { class: 'hint', text: 'No categories on this board yet.' }));
    return;
  }

  for (const category of state.categories) {
    if (category.archivedAt) continue;
    box.append(el('label', {},
      el('input', { type: 'checkbox', value: category.id, checked: selected.includes(category.id) }),
      el('span', { text: category.name })));
  }
}

/* Attachments: the page never holds the bytes for long, and never renders them. It fetches one when
   asked, hands it to the browser as a download, and revokes the object URL — because the record is a
   reference and the UI should behave as if it were. */
function renderAttachments(attachments) {
  const list = $('card-attachments');
  list.replaceChildren();

  if (attachments.length === 0) {
    list.append(el('li', {}, el('span', { class: 'hint', text: 'No files.' })));
    return;
  }

  for (const attachment of attachments) {
    list.append(el('li', {},
      el('span', { class: 'kind' }, el('span', { class: 'mark clip' })),
      el('span', { class: 'target', text: `${attachment.filename} — ${attachment.mime}, ${humanBytes(attachment.size)}, sha256 ${attachment.sha256.slice(0, 12)}…` }),
      el('button', { class: 'btn ghost', text: 'download', onclick: () => downloadAttachment(attachment.id, attachment.filename) }),
      el('button', { class: 'btn ghost', text: 'Archive', 'aria-label': `Archive attachment ${attachment.filename}`,
        title: `Archive attachment ${attachment.filename}`, onclick: async () => {
        await act(() => api('POST', `/attachments/${attachment.id}/archive`, {}));
        if (state.card) openCard(state.card.id);
      } })));
  }
}

function humanBytes(size) {
  if (size < 1024) return size + ' B';
  if (size < 1024 * 1024) return (size / 1024).toFixed(1) + ' KB';
  return (size / (1024 * 1024)).toFixed(1) + ' MiB';
}

async function downloadAttachment(id, filename) {
  const response = await fetch(`${API}/attachments/${id}`, { headers: { Authorization: 'Bearer ' + state.token } });

  if (!response.ok) {
    toast('the file could not be fetched', true);
    return;
  }

  const url = URL.createObjectURL(await response.blob());
  const link = el('a', { href: url, download: filename });

  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
}

/** An upload is multipart, so it cannot go through api() — which sets a JSON content type. The CSRF
    header is still sent: that is the guard, and it is the reason this is not a plain form post. */
async function uploadAttachment(cardId, file) {
  const body = new FormData();
  body.append('file', file);

  const response = await fetch(`${API}/cards/${cardId}/attachments`, {
    method: 'POST',
    headers: {
      Authorization: 'Bearer ' + state.token,
      'X-Board-Request': '1',
      'X-Board-Actor': 'board-ui',
    },
    body,
  });

  const text = await response.text();
  const data = text ? JSON.parse(text) : null;

  if (!response.ok) throw new Error((data && data.error) || ('HTTP ' + response.status));

  return data;
}

function renderLinks(links) {
  const list = $('card-links');
  list.replaceChildren();

  if (links.length === 0) {
    list.append(el('li', {}, el('span', { class: 'hint', text: 'No links.' })));
    return;
  }

  for (const link of links) {
    list.append(el('li', {},
      el('span', { class: 'kind' },
        el('span', { class: 'mark chain' }),
        el('span', { text: link.kind })),
      el('span', { class: 'target', text: link.target }),
      el('button', { class: 'btn ghost', text: 'Archive', 'aria-label': `Archive link ${link.target}`,
        title: `Archive link ${link.target}`, onclick: async () => {
        await act(() => api('POST', `/links/${link.id}/archive`, {}));
        if (state.card) openCard(state.card.id);
      } })));
  }
}

/** Save the card editor. Returns the updated card, or null when the server refused.
    `keepOpen` is for Launch: the form is applied first so the run happens on what is on screen. */
async function saveCard(options = {}) {
  const card = state.card;
  const categoryIds = [...$('card-categories').querySelectorAll('input:checked')].map((input) => Number(input.value));

  try {
    const saved = await api('PATCH', `/cards/${card.id}`, {
      title: $('card-title').value.trim(),
      description: $('card-description').value,
      dueDate: $('card-due').value || null,
      engineId: $('card-engine').value || 'default',
      assignedAgentId: $('card-agent').value || null,
      tier: $('card-tier').value || '', 
      categoryIds,
    }, { match: card.version });

    state.card = saved;

    if (options.keepOpen) return saved;

    $('card-dialog').close();
    await loadBoard();
    toast('Saved.');

    return saved;
  } catch (error) {
    $('card-error').textContent = error.message;
    $('card-error').hidden = false;

    return null;
  }
}

/* ---- actions ------------------------------------------------------------------------------------ */

/** Run an API call, surface the refusal, and refresh — the board is small enough to re-read. */
async function act(work) {
  try {
    await work();
    await loadBoard();
  } catch (error) {
    toast(error.message, true);
  }
}

function askText(title, label, value) {
  return new Promise((resolve) => {
    const input = el('input', { value: value || '' });
    const form = el('form', { method: 'dialog' },
      el('h2', { text: title }),
      el('label', { text: label }),
      input,
      el('footer', { class: 'sheet-actions' },
        el('span', { class: 'spacer' }),
        el('button', { class: 'btn ghost', type: 'button', text: 'Cancel', onclick: () => dialog.close() }),
        el('button', { class: 'btn', text: 'OK' })));

    const dialog = el('dialog', { class: 'sheet' }, form);
    document.body.append(dialog);

    form.addEventListener('submit', () => { resolve(input.value.trim() || null); });
    dialog.addEventListener('close', () => { resolve(null); dialog.remove(); });

    dialog.showModal();
    input.focus();
  });
}

/* ---- wiring ------------------------------------------------------------------------------------- */

$('unlock-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  const value = $('token').value.trim();
  if (!value) return;

  state.token = value;
  localStorage.setItem('board-token', value);

  try {
    await loadBoards();
    $('unlock').hidden = true;
    if (!state.board) toast('Unlocked. There is no board yet — make one.');
  } catch (error) {
    lock('The token was refused.');
  }
});

$('new-board').addEventListener('click', () => $('board-dialog').showModal());
$('board-cancel').addEventListener('click', () => $('board-dialog').close());

$('board-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  const name = $('board-name').value.trim();
  const slug = ($('board-slug').value.trim() || name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')).slice(0, 40);

  try {
    const board = await api('POST', '/boards', { slug, name, description: $('board-description').value });
    $('board-dialog').close();
    $('board-form').reset();
    state.board = board;
    await loadBoards();
    toast('Board created.');
  } catch (error) {
    toast(error.message, true);
  }
});

$('toggle-archived').addEventListener('click', async (event) => {
  state.showArchived = !state.showArchived;
  event.target.setAttribute('aria-pressed', String(state.showArchived));
  event.target.textContent = state.showArchived ? 'Hide archived' : 'Show archived';
  await loadBoards();
});

$('add-column').addEventListener('click', async () => {
  const name = await askText('Add a column', 'Name', '');
  if (name) await act(() => api('POST', `/boards/${state.board.slug}/columns`, { name }));
});

$('rename-board').addEventListener('click', async () => {
  const board = state.board;
  const name = await askText('Rename board', 'Name', board.name);
  if (name) await act(() => api('PATCH', `/boards/${board.slug}`, { name, description: board.description }, { match: board.version }));
});

$('archive-board').addEventListener('click', () =>
  act(() => api('POST', `/boards/${state.board.slug}/archive`, {}, { match: state.board.version })));

$('restore-board').addEventListener('click', () =>
  act(() => api('POST', `/boards/${state.board.slug}/restore`, {}, { match: state.board.version })));

/* ⚠️ Two things make this safe to put on a page: the API needs the board's slug as `confirm`, and the
   dialog asks for it instead of offering a yes/no. Typing the name is the difference between deleting
   the board you are looking at and deleting one you had open ten minutes ago. */
$('delete-board').addEventListener('click', async () => {
  const board = state.board;
  if (!board) return;

  const typed = await askText(`Delete "${board.name}"?`,
                              `Type ${board.slug} to confirm: everything on it is removed permanently`, '');
  if (typed === null || typed.trim().toLowerCase() !== board.slug.toLowerCase()) return;

  try {
    await api('DELETE', `/boards/${board.slug}?confirm=${encodeURIComponent(board.slug)}`);
  } catch (error) {
    toast(error.message, true);
    return;
  }

  state.board = null;
  await loadBoards();
});

$('manage-categories').addEventListener('click', () => { renderCategories(); $('categories-dialog').showModal(); });
$('categories-close').addEventListener('click', () => $('categories-dialog').close());

function renderCategories() {
  const list = $('category-list');
  list.replaceChildren();

  for (const category of state.categories) {
    list.append(el('li', {},
      el('span', { class: 'chip', style: 'background:' + (category.colour || '#8a8579'), text: category.name }),
      el('span', { class: 'target', text: category.colour || '' }),
      el('button', { class: 'btn ghost', text: 'rename', onclick: async () => {
        const name = await askText('Rename category', 'Name', category.name);
        if (name) await act(() => api('PATCH', `/categories/${category.id}`, { name, colour: category.colour }, { match: category.version }));
        renderCategories();
      } }),
      el('button', { class: 'btn ghost', text: category.archivedAt ? 'restore' : 'remove', onclick: async () => {
        await act(() => api('POST', `/categories/${category.id}/${category.archivedAt ? 'restore' : 'archive'}`, {}, { match: category.version }));
        renderCategories();
      } })));
  }
}

$('category-add').addEventListener('click', async () => {
  const name = $('category-name').value.trim();
  if (!name) return;

  try {
    await api('POST', `/boards/${state.board.slug}/categories`, { name, colour: $('category-colour').value.trim() || null });
    $('category-name').value = '';
    $('category-colour').value = '';
    await loadBoard();
    renderCategories();
  } catch (error) {
    $('category-error').textContent = error.message;
    $('category-error').hidden = false;
  }
});

$('card-cancel').addEventListener('click', () => $('card-dialog').close());
$('card-form').addEventListener('submit', (event) => { event.preventDefault(); saveCard(); });
$('card-launch').addEventListener('click', () => launchCard('work'));
$('card-plan').addEventListener('click', () => launchCard('plan'));

$('card-archive').addEventListener('click', async () => {
  await act(() => api('POST', `/cards/${state.card.id}/archive`, {}, { match: state.card.version }));
  $('card-dialog').close();
});

$('card-delete').addEventListener('click', async () => {
  const card = state.card;
  if (!card) return;

  const typed = await askText('Delete this card?', `Type ${card.id} to confirm: it is removed permanently, with its notes, links and attachments`, '');
  if (typed === null || typed.trim() !== String(card.id)) return;

  try {
    await api('DELETE', `/cards/${card.id}?confirm=${card.id}`);
  } catch (error) {
    toast(error.message, true);
    return;
  }

  $('card-dialog').close();
  await loadBoard();
});

$('card-restore').addEventListener('click', async () => {
  await act(() => api('POST', `/cards/${state.card.id}/restore`, {}, { match: state.card.version }));
  $('card-dialog').close();
});

$('attachment-add').addEventListener('click', async () => {
  const input = $('attachment-file');
  if (!input.files || input.files.length === 0) return;

  try {
    await uploadAttachment(state.card.id, input.files[0]);
    input.value = '';
    await openCard(state.card.id);
    toast('Attached.');
  } catch (error) {
    $('card-error').textContent = error.message;
    $('card-error').hidden = false;
  }
});

$('link-add').addEventListener('click', async () => {
  const target = $('link-target').value.trim();
  if (!target) return;

  try {
    await api('POST', `/cards/${state.card.id}/links`, { kind: $('link-kind').value, target });
    $('link-target').value = '';
    await openCard(state.card.id);
  } catch (error) {
    $('card-error').textContent = error.message;
    $('card-error').hidden = false;
  }
});

/* ---- engines panel ------------------------------------------------------------------------------
 * The board's own list of engines. The one it was started against is always here ("this engine") and is
 * not editable: its address is the service's own environment, and a copy in a file would be the first
 * thing to disagree with the running unit.
 * ------------------------------------------------------------------------------------------------ */

function engineForm() {
  return {
    id: $('engine-id').value.trim(),
    label: $('engine-label').value.trim(),
    host: $('engine-host').value.trim(),
    port: Number($('engine-port').value || 9797),
  };
}

function resetEngineForm() {
  state.editingEngine = null;
  $('engine-id').value = '';
  $('engine-label').value = '';
  $('engine-host').value = '';
  $('engine-port').value = '';
  $('engine-id').disabled = false;
  $('engine-save').textContent = 'Add engine';
  $('engine-cancel-edit').hidden = true;
  $('engine-edit-note').hidden = true;
}

async function openEngines() {
  $('engine-error').hidden = true;
  resetEngineForm();
  await loadEngines();
  renderEngines();
  $('engines-dialog').showModal();
}

function renderEngines() {
  const list = $('engine-list');
  list.replaceChildren();

  if (!state.engines.length) {
    list.append(el('li', {}, el('span', { class: 'hint', text: 'No engines.' })));
    return;
  }

  for (const engine of state.engines) {
    const status = el('span', { class: 'hint', text: '' });

    const buttons = [
      el('button', { class: 'btn ghost', text: 'test', onclick: () => probeEngine(engine, status) }),
    ];

    if (!engine.isDefault) {
      buttons.push(el('button', { class: 'btn ghost', text: 'edit', onclick: () => editEngine(engine) }));
      buttons.push(el('button', { class: 'btn ghost', text: 'remove', onclick: () => removeEngine(engine) }));
    }

    list.append(el('li', {},
      el('span', { class: 'kind' },
        el('span', { class: 'mark chain' }),
        el('span', { text: engine.label })),
      el('span', { class: 'target', text: `${engine.id} — ${engine.endpoint}${engine.enabled ? '' : ' (switched off)'}${engine.isDefault ? ' — the engine this board was started with' : ''}` }),
      ...buttons,
      status));
  }
}

async function probeEngine(engine, status) {
  status.textContent = 'asking…';
  state.rosters.delete(engine.id);

  try {
    const reply = await api('POST', `/engines/${engine.id}/probe`, {});
    if (reply.ok) {
      state.rosters.set(engine.id, { available: true, agents: reply.agents || [] });
      status.textContent = `${reply.agents.length} agent(s) answered`;
    } else {
      state.rosters.set(engine.id, { available: false, agents: [] });
      status.textContent = 'no answer: ' + (reply.error || 'refused');
    }
  } catch (error) {
    status.textContent = 'no answer: ' + error.message;
  }
}

function editEngine(engine) {
  state.editingEngine = engine.id;
  $('engine-id').value = engine.id;
  $('engine-id').disabled = true;
  $('engine-label').value = engine.label;
  $('engine-host').value = engine.host;
  $('engine-port').value = engine.port;
  $('engine-save').textContent = 'Save changes';
  $('engine-cancel-edit').hidden = false;
  $('engine-edit-note').hidden = false;
  $('engine-edit-note').textContent = 'Editing ' + engine.id + ' — its address may move; the id stays.';
  $('engine-error').hidden = true;
}

async function saveEngine() {
  const form = engineForm();
  $('engine-error').hidden = true;

  try {
    if (state.editingEngine) {
      await api('PUT', `/engines/${state.editingEngine}`, form);
      toast(`Saved ${state.editingEngine}.`);
    } else {
      await api('POST', '/engines', form);
      toast(`Added ${form.id || form.label}.`);
    }

    // An address change invalidates the cached roster and the cached channel on the server; mirror that here.
    state.rosters.delete(state.editingEngine || form.id);
    state.allowed.delete(state.editingEngine || form.id);

    resetEngineForm();
    await loadEngines();
    renderEngines();
  } catch (error) {
    $('engine-error').textContent = error.message;
    $('engine-error').hidden = false;
  }
}

async function removeEngine(engine) {
  if (!confirm(`Remove engine [${engine.id}] from this board? Cards naming it must be re-pointed first — the board will refuse otherwise.`)) return;

  $('engine-error').hidden = true;

  try {
    await api('DELETE', `/engines/${engine.id}`);
    state.rosters.delete(engine.id);
    state.allowed.delete(engine.id);
    await loadEngines();
    renderEngines();
    toast(`Removed ${engine.id}.`);
  } catch (error) {
    $('engine-error').textContent = error.message;
    $('engine-error').hidden = false;
  }
}

/* ---- which agents this board may assign (per engine) --------------------------------------------- */

async function openAgents() {
  $('agents-error').hidden = true;

  const picker = $('agents-engine');
  picker.replaceChildren();

  for (const engine of (state.engines.length ? state.engines : [{ id: 'default', label: 'this engine' }])) {
    picker.append(el('option', { value: engine.id, text: engine.label + (engine.endpoint ? ' — ' + engine.endpoint : '') }));
  }

  await renderAgentChoices();
  $('agents-dialog').showModal();
}

async function renderAgentChoices() {
  const engineId = $('agents-engine').value || 'default';
  const [roster, allowed] = await Promise.all([rosterFor(engineId), allowedFor(engineId)]);

  const any = allowed.length === 0;
  const list = $('agents-list');
  const note = $('agents-note');

  $('agents-any').checked = any;
  list.replaceChildren();

  if (!roster.available) {
    note.textContent = 'This engine could not be asked for its roster, so nothing can be listed or saved for it.';
    $('agents-save').disabled = true;
    return;
  }

  $('agents-save').disabled = false;
  note.textContent = `${roster.agents.length} agent(s) on this engine.`;

  for (const agent of roster.agents) {
    list.append(el('li', {},
      el('label', { class: 'chip' },
        el('input', { type: 'checkbox', value: agent, checked: !any && allowed.includes(agent) }),
        el('span', { text: agent }))));
  }

  if (!roster.agents.length) {
    list.append(el('li', {}, el('span', { class: 'hint', text: 'This engine lists no agents.' })));
  }

  applyAnyState();
}

function applyAnyState() {
  const any = $('agents-any').checked;

  for (const box of $('agents-list').querySelectorAll('input[type=checkbox]')) {
    box.disabled = any;
  }
}

async function saveAgents() {
  const engineId = $('agents-engine').value || 'default';
  const any = $('agents-any').checked;
  const agentIds = any ? [] : [...$('agents-list').querySelectorAll('input:checked')].map((box) => box.value);

  $('agents-error').hidden = true;

  try {
    const reply = await api('PUT', `/boards/${state.board.slug}/agents`, { engineId, agentIds });

    state.allowed.set(reply.engine, reply.agents || []);
    state.rosters.delete(reply.engine);
    delete assignableCache[reply.engine];

    toast(reply.agents.length === 0
      ? `This board may assign any agent on ${reply.engine}.`
      : `This board may assign ${reply.agents.length} agent(s) on ${reply.engine}.`);

    $('agents-dialog').close();
  } catch (error) {
    $('agents-error').textContent = error.message;
    $('agents-error').hidden = false;
  }
}

async function renderBurnAgents(engineId) {
  const picker = $('burn-orchestrator');
  const note = $('burn-agent-note');

  picker.replaceChildren();
  picker.append(el('option', { value: '' }, '— reading the roster… —'));
  note.textContent = '';

  const offered = await assignableFor(engineId);

  picker.replaceChildren();

  for (const agent of offered.agents) {
    picker.append(el('option', { value: agent }, agent));
  }

  if (!picker.options.length) {
    picker.append(el('option', { value: '' }, offered.available ? '— no agent is offered on this engine —' : '— the engine roster is unavailable —'));
  }

  note.textContent = offered.available
    ? `${offered.agents.length} agent(s) offered on this engine.`
    : 'The engine roster could not be read, so a burn cannot start.';
}

/* ---- start --------------------------------------------------------------------------------------- */

(async function start() {
  // Try WITHOUT a token first: over the homelab portal the EDGE has already authenticated the person
  // (its own Basic auth over TLS), and the page never holds the caller token. Only if that fails does
  // the page ask for one — which is the LAN case, or an API caller poking at it directly.
  try {
    await loadBoards();
  } catch (error) {
    if (!state.token) {
      lock();
      return;
    }

    // api() locks on a 401 by itself. Anything else is a service that is starting, restarting or
    // unreachable — say so, and KEEP the token. Forcing someone to paste a token because a restart
    // caught them mid-load is the kind of small insult that makes a tool feel unreliable.
    toast('could not reach the board: ' + error.message, true);
  }
})();


/* ---- burn down ----------------------------------------------------------------------------------
 * The board drives this, not an agent: the loop in ES.Projects launches one card at a time and waits,
 * so what this page shows is polled from the board and cannot drift from what is really happening.
 *
 * The dialog deliberately remembers the last columns per board: the choice is per-board (the boards in
 * use do not share column names), but it is the same choice every time you burn the same board.
 * ----------------------------------------------------------------------------------------------- */

let burnActive = null;

function burnStoreKey(slug) {
  return 'burn-cols-' + slug;
}

function rememberBurn(columns) {
  try {
    localStorage.setItem(burnStoreKey(state.board.slug), JSON.stringify(columns));
  } catch (ignored) { /* private mode: the dialog simply forgets */ }
}

function rememberedBurn() {
  try {
    return JSON.parse(localStorage.getItem(burnStoreKey(state.board.slug)) || 'null');
  } catch (ignored) {
    return null;
  }
}

function openBurnDialog() {
  const board = state.board;

  if (!board) return;

  $('burn-error').hidden = true;

  /* engine + orchestrator: any agent may orchestrate; the owner picks one that can plan, ON an engine.
     A card with its own engine is worked there regardless — the burn's engine is where the orchestrator
     lives and where cards with no engine of their own are worked. */
  const enginePicker = $('burn-engine');
  enginePicker.replaceChildren();

  for (const engine of (state.engines.length ? state.engines : [{ id: 'default', label: 'this engine', enabled: true, endpoint: '' }])) {
    if (!engine.enabled) continue;
    enginePicker.append(el('option', { value: engine.id, text: engine.label + (engine.endpoint ? ' — ' + engine.endpoint : '') }));
  }

  const rememberedEngine = rememberedBurn();
  if (rememberedEngine && rememberedEngine.engine && [...enginePicker.options].some((o) => o.value === rememberedEngine.engine)) {
    enginePicker.value = rememberedEngine.engine;
  }

  renderBurnAgents(enginePicker.value);

  /* pending columns: multi-select from this board's columns */
  const remembered = rememberedBurn();
  const pending = $('burn-pending');
  pending.replaceChildren();

  for (const column of state.columns) {
    const id = 'burn-col-' + column.id;
    const box = el('input', { type: 'checkbox', id, value: String(column.id) });

    if (remembered && remembered.pending && remembered.pending.includes(column.id)) {
      box.checked = true;
    }

    const label = el('label', { for: id, class: 'chip' }, box, el('span', {}, column.name));
    pending.append(label);
  }

  /* done + blocked */
  const done = $('burn-done');
  const blocked = $('burn-blocked');
  done.replaceChildren();
  blocked.replaceChildren();
  blocked.append(el('option', { value: '' }, '— leave it where it is —'));

  for (const column of state.columns) {
    done.append(el('option', { value: String(column.id) }, column.name));
    blocked.append(el('option', { value: String(column.id) }, column.name));
  }

  if (remembered && remembered.done) done.value = String(remembered.done);
  if (remembered && remembered.blocked) blocked.value = String(remembered.blocked);

  $('burn-dialog').showModal();
}

async function startBurn() {
  const error = $('burn-error');
  error.hidden = true;

  const orchestratorAgentId = $('burn-orchestrator').value;
  const pendingColumnIds = [...$('burn-pending').querySelectorAll('input:checked')]
    .map((box) => Number(box.value));
  const doneColumnIds = $('burn-done').value ? [Number($('burn-done').value)] : [];
  const blockedColumnId = $('burn-blocked').value ? Number($('burn-blocked').value) : null;

  if (!orchestratorAgentId) {
    error.textContent = 'Pick an orchestrator.';
    error.hidden = false;
    return;
  }

  if (!pendingColumnIds.length) {
    error.textContent = 'Pick at least one pending column.';
    error.hidden = false;
    return;
  }

  if (!doneColumnIds.length) {
    error.textContent = 'Pick the column that counts as done — otherwise nothing can ever finish.';
    error.hidden = false;
    return;
  }

  try {
    await api('POST', `/boards/${state.board.slug}/burn`, {
      orchestratorAgentId,
      engineId: $('burn-engine').value || 'default',
      pendingColumnIds,
      doneColumnIds,
      blockedColumnId,
    });

    rememberBurn({ pending: pendingColumnIds, done: doneColumnIds[0], blocked: blockedColumnId, engine: $('burn-engine').value || 'default' });

    $('burn-dialog').close();
    toast('Burn started — ' + orchestratorAgentId + ' is planning the order.');
    await refreshBurn();
  } catch (exc) {
    error.textContent = exc.message || String(exc);
    error.hidden = false;
  }
}

async function stopBurn() {
  if (!burnActive) return;

  try {
    await api('POST', `/burns/${burnActive.id}/stop`);
    toast('Stopping — the card in flight will finish first.');
    await refreshBurn();
  } catch (exc) {
    toast(exc.message || String(exc), true);
  }
}

async function refreshBurn() {
  const status = $('burn-status');
  const stop = $('burn-stop');

  if (!state.board || !state.token) {
    burnActive = null;
    status.hidden = true;
    stop.hidden = true;
    return;
  }

  let reply;

  try {
    reply = await api('GET', `/boards/${state.board.slug}/burn`);
  } catch (ignored) {
    return;
  }

  const burn = reply && reply.burn ? reply.burn : null;
  const active = Boolean(reply && reply.active);

  burnActive = active ? burn : null;

  if (!burn) {
    status.hidden = true;
    stop.hidden = true;
    return;
  }

  /* A finished burn is still worth showing: "completed, 7 done" is the answer to the question the
     button was pressed to ask, and it must not vanish the instant the loop exits. */
  const done = burn.cardsCompleted || 0;
  const failed = burn.cardsFailed || 0;

  status.hidden = false;
  status.textContent = active
    ? `${burn.state} — ${done} done, ${failed} parked, ${reply.pending} pending`
      + (burn.currentCardId ? ` — card #${burn.currentCardId}` : '')
    : `last burn ${burn.state} — ${done} done, ${failed} parked`;

  stop.hidden = !active;

  /* The button must not look available while the board already has a burn: pressing it only
     produced "a burn is in progress" and sent a person looking for a fault. */
  const burnButton = $('burn-down');
  burnButton.disabled = active;
  burnButton.title = active
    ? `Burn ${burn.id} is ${burn.state} — stop it first`
    : "Work this board's pending cards one at a time until none are left";

  /* The loop writes the final state; a person watching should be told once, not every poll. */
  if (['completed', 'stopped', 'paused', 'interrupted'].includes(burn.state)) {
    const stamp = burn.id + ':' + burn.state;

    if (window.__burnSeen !== stamp) {
      window.__burnSeen = stamp;
      toast(`Burn ${burn.state}: ${burn.lastReason || ''}`, burn.state === 'completed' ? false : true);
      await loadBoard();
    }
  }
}

$('burn-down').addEventListener('click', openBurnDialog);
$('burn-cancel').addEventListener('click', () => $('burn-dialog').close());
$('burn-start').addEventListener('click', startBurn);
$('burn-stop').addEventListener('click', stopBurn);

// The orchestrator's roster is that of the engine chosen above it, not one flat list.
$('burn-engine').addEventListener('change', () => renderBurnAgents($('burn-engine').value));

/* ---- engines and agents panels ------------------------------------------------------------------ */

$('engines-open').addEventListener('click', openEngines);
/* ---- tiers ---------------------------------------------------------------------------------------
   ⚠️ The model is on the row because a tier is really a claim about a MODEL: "this one may design" is
   "I trust the thing behind this id with a decision that is expensive to undo". Editing it without
   seeing that would be guessing. */
const TIERS = ['mechanical', 'standard', 'design'];
const tierState = { map: {}, agents: [], engines: [], engine: 'default' };

async function openTiers() {
  $('tier-error').hidden = true;
  await loadTiers();
  $('tiers-dialog').showModal();
}

async function loadTiers() {
  const map = await api('GET', '/tiers');

  tierState.map = map.tiers || {};
  tierState.engines = map.engines || [];

  if (!tierState.engines.some((e) => e.id === tierState.engine)) {
    tierState.engine = (tierState.engines[0] || { id: 'default' }).id;
  }

  renderTierEngines();
  await loadTierAgents();
}

function renderTierEngines() {
  const select = $('tier-engine');
  select.replaceChildren();

  for (const engine of tierState.engines) {
    select.append(el('option', { value: engine.id, text: engine.label + (engine.enabled ? '' : ' (switched off)') }));
  }

  if (!tierState.engines.length) {
    select.append(el('option', { value: 'default', text: 'this engine' }));
  }

  select.value = tierState.engine;
}

async function loadTierAgents() {
  const facts = await api('GET', '/agents?detail=1&engine=' + encodeURIComponent(tierState.engine));

  tierState.agents = facts.detail || [];
  renderTiers();
}

/* ⚠️ Membership is per (engine, agent). A tick is an entry, not a bare id — two engines can both run a
   software-1, and one tick must not mean both. */
const inTier = (tier, agentId) =>
  (tierState.map[tier] || []).some((e) =>
    (e.engine || 'default').toLowerCase() === tierState.engine.toLowerCase()
    && (e.agent || '').toLowerCase() === agentId.toLowerCase());

function renderTiers() {
  const body = $('tier-rows');
  body.replaceChildren();

  for (const agent of tierState.agents) {
    const cells = TIERS.map((tier) => {
      const box = el('input', { type: 'checkbox', checked: inTier(tier, agent.id) });

      box.addEventListener('change', () => {
        const list = (tierState.map[tier] || []).filter((e) =>
          !((e.engine || 'default').toLowerCase() === tierState.engine.toLowerCase()
            && (e.agent || '').toLowerCase() === agent.id.toLowerCase()));

        if (box.checked) list.push({ engine: tierState.engine, agent: agent.id });

        tierState.map[tier] = list;
      });

      return el('td', {}, box);
    });

    body.append(el('tr', {},
      el('td', {},
        el('strong', { text: agent.name || agent.id }),
        el('span', { class: 'hint', text: ' ' + agent.id })),
      el('td', { class: 'hint', text: agent.model || 'no model' }),
      el('td', { class: 'hint', text: String(agent.liveCards || 0) }),
      ...cells));
  }

  if (!tierState.agents.length) {
    body.append(el('tr', {}, el('td', { colspan: '6', class: 'hint',
      text: 'No agents on engine ' + tierState.engine + '.' })));
  }
}

async function saveTiers() {
  $('tier-error').hidden = true;

  const sending = {};
  for (const tier of TIERS) sending[tier] = tierState.map[tier] || [];

  try {
    const saved = await api('PUT', '/tiers', { tiers: sending });
    tierState.map = saved.tiers || {};
    renderTiers();
    toast('Tiers saved.');
  } catch (error) {
    $('tier-error').hidden = false;
    $('tier-error').textContent = error.message;
  }
}

$('tier-engine').addEventListener('change', async () => {
  tierState.engine = $('tier-engine').value || 'default';
  await loadTierAgents();
});

$('manage-tiers').addEventListener('click', openTiers);
$('tiers-close').addEventListener('click', () => $('tiers-dialog').close());
$('tier-refresh').addEventListener('click', loadTiers);
$('tier-save').addEventListener('click', saveTiers);

$('engines-close').addEventListener('click', () => $('engines-dialog').close());
$('engine-save').addEventListener('click', saveEngine);
$('engine-cancel-edit').addEventListener('click', resetEngineForm);
$('engine-refresh').addEventListener('click', async () => { await loadEngines(); renderEngines(); });

$('manage-agents').addEventListener('click', openAgents);
$('agents-close').addEventListener('click', () => $('agents-dialog').close());
$('agents-engine').addEventListener('change', renderAgentChoices);
$('agents-any').addEventListener('change', applyAnyState);
$('agents-save').addEventListener('click', saveAgents);

// ⚠️ Changing the engine in the card editor CLEARS the agent: an id is per engine, so keeping the old one
// would offer to save a `software-1` that belongs to the engine this card just left.
$('card-engine').addEventListener('change', async () => {
  const engineId = $('card-engine').value || 'default';

  $('card-error').hidden = true;
  await refreshCardAgents(engineId);
  renderAgentSelect(null, engineId);

  const offered = assignableCache[engineId] || { available: false };
  $('card-launch').disabled = offered.available !== true;
  $('card-plan').disabled = offered.available !== true;
});

setInterval(refreshBurn, 5000);
