// VERA20k platform page: the lobby reads the server's own /v1/lobby, the other
// tabs are the parts that need backend storage the server does not have yet.

// Same origin: nginx forwards /v1 to the lobby. A sibling origin would need
// CORS on every response because this page is cross-origin isolated.
const LOBBY = '';
const $ = id => document.getElementById(id);

// ---------------------------------------------------------------- tabs ---
const views = ['lobby', 'single', 'maps', 'mods', 'stats'];
let campaignsLoaded = false;
let pendingMission = null;
let lastProbe = null;
function show(name) {
    for (const view of views) {
        $(`view-${view}`).classList.toggle('hidden', view !== name);
    }
    for (const button of $('tabs').querySelectorAll('button')) {
        button.setAttribute('aria-selected', String(button.dataset.view === name));
    }
    if (name === 'lobby') void refresh();
    if (name === 'single' && !campaignsLoaded) { campaignsLoaded = true; void loadCampaigns(); }
    if (name === 'stats') void refreshMember();
}
$('tabs').addEventListener('click', event => {
    const button = event.target.closest('button[data-view]');
    if (button) show(button.dataset.view);
});

// ------------------------------------------------------------- filters ---
const filters = { mode: 'all', search: '', hideFull: false, hideLocked: false };

for (const button of document.querySelectorAll('.filters .seg button')) {
    button.addEventListener('click', () => {
        for (const other of document.querySelectorAll('.filters .seg button')) {
            other.setAttribute('aria-pressed', String(other === button));
        }
        filters.mode = button.dataset.filter;
        render();
    });
}
for (const button of document.querySelectorAll('.quick .modes button')) {
    button.addEventListener('click', () => {
        for (const other of document.querySelectorAll('.quick .modes button')) {
            other.setAttribute('aria-pressed', String(other === button));
        }
    });
}
$('room-search').addEventListener('input', event => {
    filters.search = event.target.value.trim().toLowerCase();
    render();
});
$('hide-full').addEventListener('change', event => {
    filters.hideFull = event.target.checked;
    render();
});
$('hide-locked').addEventListener('change', event => {
    filters.hideLocked = event.target.checked;
    render();
});

// --------------------------------------------------------------- data ---
let last = { rooms: [], online: 0, in_game: 0, open_games: 0, games_total: 0 };

const esc = text => String(text ?? '').replace(/[&<>"']/g,
    ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch]));

function render() {
    const body = $('rooms').querySelector('tbody');
    const rows = last.rooms.filter(room => {
        if (filters.mode === 'waiting' && room.started) return false;
        if (filters.mode === 'playing' && !room.started) return false;
        if (filters.hideFull && room.full) return false;
        if (filters.hideLocked && room.password) return false;
        if (filters.search) {
            const hay = (room.name + ' ' + room.map + ' ' + room.owner).toLowerCase();
            if (!hay.includes(filters.search)) return false;
        }
        return true;
    });

    body.innerHTML = rows.map(room => {
        const percent = Math.min(100, 100 * room.users / Math.max(1, room.max_users));
        const state = room.started
            ? '<span class="state playing">游戏中</span>'
            : '<span class="state wait">等待中</span>';
        const action = room.started
            ? '<button class="btn sm">观战</button>'
            : room.full
                ? '<button class="btn sm" disabled>已满</button>'
                : '<button class="btn sm primary">加入</button>';
        return `<tr>
          <td>
            <div class="room-name">${esc(room.name)}${room.password ? '<span class="lock">🔒</span>' : ''}</div>
            <div class="owner">房主 ${esc(room.owner || '—')}</div>
          </td>
          <td>${esc(room.map)}</td>
          <td>${esc(room.mode)}</td>
          <td><div class="seat${room.full ? ' full' : ''}">
              <span>${room.users}/${room.max_users}</span>
              <span class="bar"><i style="width:${percent}%"></i></span>
          </div></td>
          <td>${state}</td>
          <td>${action}</td>
        </tr>`;
    }).join('');

    $('rooms-empty').classList.toggle('hidden', rows.length > 0);
    $('rooms').classList.toggle('hidden', rows.length === 0);

    $('sd-online').textContent = last.online;
    $('sd-playing').textContent = last.in_game;
    $('sd-open').textContent = last.open_games;
    $('sd-total').textContent = last.games_total;
    $('st-total').textContent = last.games_total;
}

async function refresh() {
    try {
        const response = await fetch(LOBBY + '/v1/lobby', { cache: 'no-store' });
        if (!response.ok) throw new Error(String(response.status));
        last = await response.json();
        $('net-status').textContent = '在线';
        $('net-status').style.color = 'var(--ok)';
        render();
    } catch (error) {
        $('net-status').textContent = '服务器不可达';
        $('net-status').style.color = 'var(--err)';
    }
}


// --------------------------------------------------------------- engine ---
// The same bindings the launcher page uses: mount the game files, probe what
// the installation offers, then start straight into a spawn.ini.
let engine = null;
let mounted = false;
/// The background warm-up: resolved once the engine and the game files are
/// ready, so the single-player tab never waits for them.
let warm = null;
let warmStep = '';

const BOOT_STEPS = [
    ['载入引擎…', 10],
    ['启用工作线程…', 30],
    ['读取游戏资源…', 45],
    ['挂载资源…', 70],
    ['分析可玩内容…', 90],
];

async function ensureEngine(status) {
    if (engine) return engine;
    status?.('载入引擎…');
    engine = await import('./pkg/vera20k.js');
    await engine.default();
    if (engine.initThreadPool) {
        const workers = Math.max(1, (navigator.hardwareConcurrency ?? 2) - 1);
        await engine.initThreadPool(workers);
        status?.(`已启用 ${workers} 个工作线程`);
    }
    engine.set_lifecycle_callback(event => {
        if (event?.type === 'match-ended') onMatchEnded(event.match ?? {});
    });
    return engine;
}

/** Mount an already-downloaded pack, or the browser's own OPFS copy. */
async function ensurePack() {
    if (mounted) return true;
    const root = await navigator.storage.getDirectory();
    let folder;
    try { folder = await root.getDirectoryHandle('vera20k-game-files'); }
    catch { return false; }
    const handles = [];
    const walk = async (dir, prefix) => {
        for await (const [name, entry] of dir.entries()) {
            const path = prefix ? `${prefix}/${name}` : name;
            if (entry.kind === 'directory') await walk(entry, path);
            else handles.push([path, entry]);
        }
    };
    await walk(folder, '');
    if (!handles.length) return false;
    await engine.mount_retail(handles);
    await engine.fonts_ready?.();
    mounted = true;
    return true;
}

// ---------------------------------------------------------------- single ---
const RESOURCE = /\.(mix|mmx|yrm|map|ini|pkt|csf|fnt|wav|aud|shp|pal|vxl|hva|tmp|pcx|bik)$/i;

/** Load the engine and the game files once, in the background. */
function warmEngine() {
    if (warm) return warm;
    warm = (async () => {
        const say = (text, percent) => {
            warmStep = text;
            const bar = $('boot-bar');
            if (bar) bar.style.width = percent + '%';
            const msg = $('boot-step');
            if (msg) msg.textContent = text;
        };
        say('载入引擎…', 10);
        await ensureEngine();
        say('启用工作线程…', 30);
        // The pack lives in the launcher's OPFS folder; without one the engine
        // still loads, and the single-player tab explains what to do.
        const folder = await navigator.storage.getDirectory()
            .then(root => root.getDirectoryHandle('vera20k-game-files'))
            .catch(() => null);
        if (!folder) {
            say('没有找到游戏资源', 100);
            return { ready: false, reason: 'no-files' };
        }
        say('挂载资源…', 70);
        if (!(await ensurePack())) {
            say('资源目录为空', 100);
            return { ready: false, reason: 'no-files' };
        }
        say('分析可玩内容…', 90);
        // probe() loads the rules synchronously and can take seconds; give the
        // thread pool a turn first so the mount settles.
        await new Promise(resolve => setTimeout(resolve, 60));
        let probe;
        try {
            probe = JSON.parse(engine.probe());
        } catch (error) {
            console.warn('[vera] probe failed, retrying:', error);
            await new Promise(resolve => setTimeout(resolve, 400));
            probe = JSON.parse(engine.probe());
        }
        const campaigns = probe.campaigns ?? [];
        console.info('[vera] probe keys:', Object.keys(probe),
            'campaigns:', campaigns.length, campaigns.slice(0, 2));
        lastProbe = probe;
        say('就绪', 100);
        return { ready: true, probe };
    })().catch(error => {
        say('加载失败：' + String(error?.message ?? error), 100);
        return { ready: false, reason: String(error?.message ?? error) };
    });
    return warm;
}

/** The single-player tab: reuse the warm-up, then draw the campaigns. */
async function loadCampaigns() {
    const result = await warmEngine();
    if (!result.ready) {
        $('res-status').innerHTML = result.reason === 'no-files'
            ? '游戏资源：<span style="color:var(--warn)">未准备</span> · <a href="/">去启动器准备资源</a>'
            : `<span style="color:var(--err)">加载失败：${esc(result.reason)}</span>`;
        return;
    }
    const probe = result.probe;
    $('res-status').innerHTML =
        `游戏资源：<span style="color:var(--ok)">已就绪</span> · 版本 ${esc(probe.version)}`;
    // The manifest's campaign list, with the shape the engine actually sent.
    const campaigns = probe.campaigns ?? [];
    if (!campaigns.length) {
        console.warn('[vera] probe.campaigns is empty; top-level keys:', Object.keys(probe));
        $('campaigns').innerHTML =
            '<p style="color:var(--warn);font-size:12.5px">' +
            '这个安装没有上报战役（probe.campaigns 为空）。' +
            '检查浏览器控制台的 <code>[vera]</code> 输出。</p>';
        return;
    }
    try {
        renderCampaigns(campaigns);
    } catch (error) {
        console.error('[vera] renderCampaigns failed:', error, campaigns);
        $('campaigns').innerHTML =
            `<p style="color:var(--err);font-size:12.5px">战役渲染失败：${esc(String(error))}</p>`;
    }
}

// The probe reports one campaign entry per [Battles] row: ALL1..ALLn and
// SOV1..SOVn. The retail menu shows two lines, so group by the id's side
// prefix and stitch their mission chains in list order.
// Campaign progress lives in localStorage: a mission is ticked once the engine
// reports a win for it, and the next one unlocks.
const PROGRESS_KEY = 'vera20k-campaign-progress';
const progress = (() => {
    try { return JSON.parse(localStorage.getItem(PROGRESS_KEY) ?? '{}'); }
    catch { return {}; }
})();
const saveProgress = () => {
    try { localStorage.setItem(PROGRESS_KEY, JSON.stringify(progress)); } catch {}
};
const missionKey = (campaignId, scenario) => `${campaignId}/${scenario}`;
const isWon = (campaignId, scenario) => progress[missionKey(campaignId, scenario)] === true;

const SIDES = {
    ALL: '盟军战役 · 爱国者之力',
    SOV: '苏军战役 · 毁灭进行曲',
};

function sideOf(campaign) {
    const id = String(campaign.id ?? '').toUpperCase();
    const match = id.match(/^([A-Z]{3})/);
    return match ? match[1] : id.slice(0, 3);
}

/** The two campaign lines, each with its missions in probe order. */
function campaignLines(campaigns) {
    const lines = new Map();
    for (const campaign of campaigns) {
        if (campaign.debug_only) continue;
        const side = sideOf(campaign);
        if (!lines.has(side)) {
            lines.set(side, {
                side,
                title: SIDES[side] ?? campaign.description ?? side,
                missions: [],
            });
        }
        const line = lines.get(side);
        const missions = campaign.missions?.length
            ? campaign.missions
            : [{ scenario: campaign.scenario, name: campaign.name }];
        for (const mission of missions) {
            if (line.missions.some(m => m.scenario === mission.scenario)) continue;
            line.missions.push({
                scenario: mission.scenario,
                name: mission.name || mission.scenario,
                campaignId: campaign.id,
            });
        }
    }
    return [...lines.values()];
}

function renderCampaigns(campaigns) {
    const host = $('campaigns');
    if (!campaigns.length) {
        host.innerHTML = '<p style="color:var(--dim);font-size:13px">这个安装没有可玩的战役。</p>';
        return;
    }
    const lines = campaignLines(campaigns);
    host.innerHTML = lines.map(line => {
        const won = line.missions.filter(m => isWon(m.campaignId, m.scenario)).length;
        const levels = line.missions.map((mission, i) => {
            const done = isWon(mission.campaignId, mission.scenario);
            const unlocked = i === 0 || isWon(line.missions[i - 1].campaignId, line.missions[i - 1].scenario);
            return `<button class="lvl${done ? ' done' : ''}${unlocked ? '' : ' locked'}"
                data-scenario="${esc(mission.scenario)}"
                data-campaign="${esc(mission.campaignId)}"
                data-name="${esc(mission.name)}"
                title="${esc(mission.name)}"
                ${unlocked ? '' : 'disabled'}>${done ? '✓' : (i + 1)}</button>`;
        }).join('');
        return `<div class="campaign">
          <div class="camp-head">
            <div>
              <h3>${esc(line.title)}</h3>
              <div class="prog">进度 ${won}/${line.missions.length}</div>
            </div>
          </div>
          <div class="levels">${levels}</div>
        </div>`;
    }).join('');
}

/** The hover card: a mission's name and description under its number. */
function missionTip(button) {
    $('tip-name').textContent = button.dataset.name;
    $('tip-desc').textContent = button.dataset.desc || '';
    $('tip').hidden = false;
    const box = button.getBoundingClientRect();
    const tip = $('tip').getBoundingClientRect();
    $('tip').style.left = Math.max(8, Math.min(box.left, innerWidth - tip.width - 8)) + 'px';
    $('tip').style.top = (box.bottom + 8) + 'px';
}

/** Start one mission in this page: spawn.ini plus start_spawn. */
async function playMission(scenario, difficulty) {
    const boot = $('boot');
    const msg = $('boot-msg');
    const bar = boot.querySelector('.bar i');
    boot.hidden = false;
    msg.textContent = '准备开局…';
    bar.style.width = '40%';

    // Hide the platform behind the canvas once the engine takes over.
    const spawn = [
        '[Settings]',
        'PlayerCount=1',
        `Scenario=${scenario}`,
        'IsSinglePlayer=yes',
        `Difficulty=${difficulty}`,
        'Side=0',
        'BuildOffAlly=no',
        '',
    ].join('\n');

    try {
        if (!engine.can_start_spawn?.()) throw new Error('引擎正在运行或已退出，请刷新页面');
        msg.textContent = '载入战场…';
        bar.style.width = '80%';
        const canvas = $('game');
        engine.start_spawn(canvas, engineStatus, spawn);
        canvas.hidden = false;
        canvas.focus();
        boot.hidden = true;
        document.body.style.overflow = 'hidden';
    } catch (error) {
        boot.hidden = true;
        addChat('', '开局失败：' + String(error), true);
    }
}

/** A finished match: tick the mission when the engine reports a win. */
function onMatchEnded(report) {
    if (!pendingMission || !report) return;
    const won = String(report.result ?? '').toLowerCase() === 'won';
    if (!won) return;
    progress[missionKey(pendingMission.campaign, pendingMission.scenario)] = true;
    saveProgress();
}

/** The engine's status callback: Exited returns to the platform page. */
function engineStatus(message) {
    if (message === 'Exited') {
        const canvas = $('game');
        canvas.hidden = true;
        document.body.style.overflow = '';
        if (pendingMission && lastProbe) {
            renderCampaigns(lastProbe.campaigns ?? []);
            pendingMission = null;
        }
        return;
    }
    // In-game messages stay in the canvas; nothing to draw here.
}

/**
 * Difficulty and the campaign buttons.
 */
$('difficulty')?.addEventListener('change', () => {});
document.addEventListener('mouseover', event => {
    const level = event.target.closest('.lvl');
    if (level) missionTip(level);
});
document.addEventListener('mouseout', event => {
    if (event.target.closest('.lvl')) $('tip').hidden = true;
});
const difficultyOf = () => Number($('difficulty')?.value ?? 1);

document.addEventListener('click', event => {
    const start = event.target.closest('button[data-scenario]');
    if (start) {
        pendingMission = {
            campaign: start.dataset.campaign ?? '',
            scenario: start.dataset.scenario,
        };
        $('tip').hidden = true;
        void playMission(start.dataset.scenario, difficultyOf());
        return;
    }
    if (!event.target.closest('#tip')) $('tip').hidden = true;
    const stab = event.target.closest('button[data-stab]');
    if (stab) {
        for (const other of document.querySelectorAll('button[data-stab]')) {
            other.setAttribute('aria-pressed', String(other === stab));
        }
        const campaign = stab.dataset.stab === 'campaign';
        $('campaigns').classList.toggle('hidden', !campaign);
        $('skirmish-panel').classList.toggle('hidden', campaign);
        if (!campaign) renderSkirmish();
    }
});

// ----------------------------------------------------------------- feed ---
// One WebSocket carries the lobby list and this session's events. The server
// sends a line only when something changed, plus a ping every twenty seconds.
const FEED_URL = () => {
    const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
    return `${scheme}://${location.host}/feed`;
};

let feed = null;
let feedRetry = 0;
let feedWanted = false;

function connectFeed() {
    feedWanted = true;
    if (feed && (feed.readyState === WebSocket.OPEN || feed.readyState === WebSocket.CONNECTING)) return;

    let socket;
    try { socket = new WebSocket(FEED_URL()); }
    catch { scheduleFeedRetry(); return; }
    feed = socket;

    socket.addEventListener('open', () => {
        feedRetry = 0;
        $('net-status').textContent = '在线';
        $('net-status').style.color = 'var(--ok)';
        // The session token may arrive after the socket; send whichever we hold.
        if (session?.token) socket.send(JSON.stringify({ token: session.token }));
    });

    socket.addEventListener('message', event => {
        let message;
        try { message = JSON.parse(event.data); } catch { return; }
        if (message.kind === 'lobby' && message.data) {
            last = { rooms: message.data.rooms ?? [], online: message.data.online ?? 0,
                     in_game: message.data.in_game ?? 0, open_games: message.data.open_games ?? 0,
                     games_total: message.data.games_total ?? last.games_total };
            render();
            return;
        }
        if (message.kind === 'events' && Array.isArray(message.data)) {
            for (const event of message.data) {
                if (event.kind === 'chat') addChat(event.payload?.from?.name ?? '?', event.payload?.text ?? '');
                else if (event.kind === 'game_started') addChat('', '对局开始', true);
                else if (event.kind === 'member_joined' && event.payload?.member?.name) {
                    addChat('', event.payload.member.name + ' 加入了房间', true);
                } else if (event.kind === 'member_left' && event.payload?.name) {
                    addChat('', event.payload.name + ' 离开了房间', true);
                }
            }
            return;
        }
        // A ping needs no answer; it only keeps the connection warm.
    });

    socket.addEventListener('close', () => {
        feed = null;
        if (!feedWanted) return;
        $('net-status').textContent = '重连中…';
        $('net-status').style.color = 'var(--warn)';
        scheduleFeedRetry();
    });

    socket.addEventListener('error', () => { try { socket.close(); } catch {} });
}

/** Back off from one second to thirty, then keep trying. */
function scheduleFeedRetry() {
    feedRetry = Math.min(feedRetry + 1, 5);
    const wait = Math.min(1000 * 2 ** (feedRetry - 1), 30000);
    setTimeout(() => { if (feedWanted) connectFeed(); }, wait);
}

/** Tell the feed which session to read events for, once one exists. */
function feedAttach(token) {
    if (feed?.readyState === WebSocket.OPEN) feed.send(JSON.stringify({ token }));
}

// Reconnect when the tab returns: a background tab's socket may be dropped.
document.addEventListener('visibilitychange', () => {
    if (document.visibilityState !== 'visible') return;
    feedWanted = true;
    if (!feed) connectFeed();
});

// ---------------------------------------------------------------- chat ---
// The lobby's public channel needs a session; this page joins as a guest and
// polls the same events endpoint the game uses.
let session = null;

async function joinChat() {
    const name = 'web' + Math.floor(Math.random() * 90000 + 10000);
    try {
        const response = await fetch(LOBBY + '/v1/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ nickname: name, protocol: 4 }),
        });
        if (!response.ok) return null;
        session = await response.json();
        $('who').textContent = name;
        feedAttach(session.token);
        return session;
    } catch { return null; }
}

let cursor = 0;

async function pollEvents() {
    if (!session) return;
    try {
        const response = await fetch(`${LOBBY}/v1/events?after=${cursor}`, {
            headers: { Authorization: 'Bearer ' + session.token },
            cache: 'no-store',
        });
        if (!response.ok) return;
        const data = await response.json();
        cursor = data.cursor ?? cursor;
        for (const event of data.events ?? []) {
            if (event.kind !== 'chat') continue;
            addChat(event.payload?.from?.name ?? '?', event.payload?.text ?? '');
        }
    } catch {}
}

function addChat(who, text, system = false) {
    const log = $('chat-log');
    const empty = log.querySelector('.sys');
    if (empty) empty.remove();
    const line = document.createElement('p');
    if (system) {
        line.className = 'sys';
        line.textContent = text;
    } else {
        line.innerHTML = `<span class="who">${esc(who)}</span>${esc(text)}`;
    }
    log.append(line);
    log.scrollTop = log.scrollHeight;
}

$('chat-send').addEventListener('click', sendChat);
$('chat-text').addEventListener('keydown', event => {
    if (event.key === 'Enter') sendChat();
});

async function sendChat() {
    const field = $('chat-text');
    const text = field.value.trim();
    if (!text || !session) return;
    field.value = '';
    try {
        await fetch(LOBBY + '/v1/commands', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: 'Bearer ' + session.token,
            },
            body: JSON.stringify({ request_id: Date.now(), after: cursor, operation: 'chat', payload: { text } }),
        });
    } catch {}
}


// --------------------------------------------------------------- account ---
let account = null;
const ACCOUNT_KEY = 'vera20k-account-token';

const dialog = $('account-dialog');
let acctMode = 'signin';

function setAcctMode(mode) {
    acctMode = mode;
    $('acct-title').textContent = mode === 'signin' ? '登录' : '注册';
    $('acct-submit').textContent = mode === 'signin' ? '登录' : '注册';
    for (const button of dialog.querySelectorAll('[data-acct]')) {
        button.setAttribute('aria-pressed', String(button.dataset.acct === mode));
    }
    $('acct-msg').textContent = '';
    $('acct-msg').className = '';
}

for (const button of dialog.querySelectorAll('[data-acct]')) {
    button.addEventListener('click', () => setAcctMode(button.dataset.acct));
}
$('account-open').addEventListener('click', () => {
    dialog.showModal();
    setAcctMode(account ? 'signin' : 'signin');
    $('acct-name').value = account?.name ?? '';
    $('acct-name').focus();
});
$('acct-close').addEventListener('click', () => dialog.close());
$('acct-submit').addEventListener('click', () => void submitAccount());
$('acct-pass').addEventListener('keydown', e => { if (e.key === 'Enter') void submitAccount(); });

async function submitAccount() {
    const name = $('acct-name').value.trim();
    const password = $('acct-pass').value;
    const msg = $('acct-msg');
    msg.className = '';
    msg.textContent = '请稍候…';
    try {
        if (acctMode === 'register') {
            const created = await fetch(LOBBY + '/v1/accounts', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ name, password }),
            });
            if (!created.ok) {
                const body = await created.json().catch(() => ({}));
                throw new Error(body?.error?.message ?? ('注册失败 ' + created.status));
            }
        }
        const response = await fetch(LOBBY + '/v1/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ nickname: name, protocol: 4, password }),
        });
        const body = await response.json().catch(() => ({}));
        if (!response.ok) throw new Error(body?.error?.message ?? ('登录失败 ' + response.status));
        account = body.account ?? { name, id: body.player_id };
        localStorage.setItem(ACCOUNT_KEY, body.token);
        session = { token: body.token, player_id: body.player_id };
        $('who').textContent = account.name;
        $('account-open').textContent = '账号';
        dialog.close();
        feedAttach(body.token);
        addChat('', '已登录为 ' + account.name, true);
        void refreshMember();
    } catch (error) {
        msg.className = '';
        msg.textContent = String(error.message ?? error);
    }
}

/** Load the signed-in player's record for the stats tab. */
async function refreshMember() {
    const token = localStorage.getItem(ACCOUNT_KEY);
    if (!token) { $('stats-member').style.display = 'none'; return; }
    try {
        const response = await fetch(LOBBY + '/v1/accounts/me', {
            headers: { Authorization: 'Bearer ' + token },
            cache: 'no-store',
        });
        if (!response.ok) {
            if (response.status === 401) localStorage.removeItem(ACCOUNT_KEY);
            $('stats-member').style.display = 'none';
            return;
        }
        const me = await response.json();
        $('stats-member').style.display = 'block';
        $('member-head').textContent =
            `${me.name} · 胜 ${me.wins} / 负 ${me.losses} / 平 ${me.draws}`;
        const body = $('member-matches').querySelector('tbody');
        body.innerHTML = (me.matches ?? []).map(row => {
            const when = new Date((row.ended_at ?? 0) * 1000).toLocaleString();
            const label = row.result === 'won' ? '胜' : row.result === 'lost' ? '负' : '平';
            const tone = row.result === 'won' ? 'var(--ok)' : row.result === 'lost' ? 'var(--err)' : 'var(--dim)';
            return `<tr><td>${esc(when)}</td>
              <td style="color:${tone}">${label}</td>
              <td>${esc(row.map || '—')}</td>
              <td>${esc(row.mode || '—')}</td></tr>`;
        }).join('');
        $('member-empty').style.display = (me.matches ?? []).length ? 'none' : 'block';
    } catch {
        $('stats-member').style.display = 'none';
    }
}

/** A stored token still names its player after a reload. */
async function resumeAccount() {
    const token = localStorage.getItem(ACCOUNT_KEY);
    if (!token) return;
    try {
        const response = await fetch(LOBBY + '/v1/accounts/me', {
            headers: { Authorization: 'Bearer ' + token },
            cache: 'no-store',
        });
        if (!response.ok) { localStorage.removeItem(ACCOUNT_KEY); return; }
        const me = await response.json();
        account = me;
        session = { token, player_id: me.id };
        $('who').textContent = me.name;
        $('account-open').textContent = '账号';
        feedAttach(token);
    } catch {}
}


// ------------------------------------------------------------- skirmish ---
// One human against AI, launched as a plain Skirmish: PlayerCount=1 with no
// [Relay] section, the offline branch spawn.md documents. The engine lists no
// maps, so a launch makes one with generate_map (the browser's only path) or
// takes a .map file the player picks.

const COUNTRIES = [
    ['random', '随机'], ['America', '美国'], ['Britain', '英国'], ['France', '法国'],
    ['Germany', '德国'], ['Libya', '利比亚'], ['Iraq', '伊拉克'], ['Cuba', '古巴'],
    ['Russia', '苏俄'], ['Yuri', '尤里'], ['Asia', '朝鲜'], ['Republic', '韩国'],
];
const COLORS = ['随机', '蓝', '绿', '橙', '紫', '红', '金', '青'];
const COLOR_HEX = ['#8a8a9e', '#4a6fd4', '#4aa85e', '#d78b3a', '#8a4ad4', '#d4474a', '#d4b53a', '#3ab0c8'];
const MAP_TYPES = [['1', '大陆'], ['0', '群岛'], ['2', '团队大陆'], ['3', '内陆'], ['4', '山地']];
const THEATERS = [['0', '温带'], ['1', '雪地']];
const SIZES = [['0', '小'], ['1', '中'], ['2', '大'], ['3', '特大'],
               ['4', '160'], ['5', '250'], ['6', '350'], ['7', '500']];

let skRows = [{ me: true, country: 'Yuri', color: 1, position: 0, difficulty: 1 }];
let skMap = { mode: 'random', name: '', players: 2, bytes: null };

const myName = () => account?.name ?? session ? 'Player' : 'Player';

/** One column of the player table: a select whose value is a row field. */
function skSelect(field, options, current, disabled) {
    return `<select data-f="${field}"${disabled ? ' disabled' : ''}>` +
        options.map(([value, label]) =>
            `<option value="${value}"${String(current) === String(value) ? ' selected' : ''}>${label}</option>`
        ).join('') + '</select>';
}

function skRowHtml(row, index) {
    const isMe = row.me === true;
    const swatch = COLOR_HEX[row.color] ?? '#8a8a9e';
    const who = `<span class="swatch" style="background:${swatch}"></span>` +
        (isMe ? esc(myName()) + '<span style="color:var(--dim);font-size:11px">你</span>'
              : 'AI ' + index);
    const difficulty = [['0', '难'], ['1', '中等'], ['2', '简单']];
    const positions = [['0', '自动'], ['1', '1'], ['2', '2'], ['3', '3'], ['4', '4'],
                       ['5', '5'], ['6', '6'], ['7', '7'], ['8', '8']];
    return `<div class="row${isMe ? ' me' : ''}" data-row="${index}">
      <div class="who">${who}</div>
      ${skSelect('country', COUNTRIES, row.country, isMe && false)}
      ${skSelect('color', COLORS.map((label, i) => [String(i), label]), row.color, false)}
      ${skSelect('position', positions, row.position, false)}
      ${isMe
        ? '<span></span>'
        : `<div style="display:flex;gap:6px;align-items:center">
             ${skSelect('difficulty', difficulty, row.difficulty, false)}
             <button class="drop" data-drop="${index}" title="移除">×</button>
           </div>`}
    </div>`;
}

function renderSkirmish() {
    $('sk-rows').innerHTML = skRows.map(skRowHtml).join('');
    $('sk-add').disabled = skRows.length >= 8;
}

$('sk-rows')?.addEventListener('change', event => {
    const field = event.target.dataset.f;
    const row = event.target.closest('[data-row]');
    if (!field || !row) return;
    const index = Number(row.dataset.row);
    const value = event.target.value;
    if (field === 'color' || field === 'position' || field === 'difficulty') {
        skRows[index][field] = Number(value);
    } else {
        skRows[index][field] = value;
    }
    // Only the swatch depends on the colour; redrawing keeps it in step.
    if (field === 'color') renderSkirmish();
});

$('sk-rows')?.addEventListener('click', event => {
    const drop = event.target.closest('[data-drop]');
    if (!drop) return;
    skRows.splice(Number(drop.dataset.drop), 1);
    renderSkirmish();
});

$('sk-add')?.addEventListener('click', () => {
    if (skRows.length >= 8) return;
    skRows.push({ me: false, country: 'random', color: 0, position: 0, difficulty: 1 });
    renderSkirmish();
});

/** The .SED text generate_map reads, from the setup controls. */
function buildSed(seed) {
    const ai = Math.max(1, skRows.filter(row => !row.me).length);
    const size = $('sk-size')?.value ?? '2';
    return [
        '[RandomMap]',
        `Width=${size}`,
        `Height=${size}`,
        `NumPlayers=${ai + 1}`,
        `Seed=${seed}`,
        `MapType=${$('sk-type')?.value ?? '1'}`,
        `Theater=${$('sk-theater')?.value ?? '0'}`,
        'VeraFair=yes',
        '',
    ].join('\n');
}

/**
 * Make the map a launch plays: a random one from the setup, or the .map the
 * player picked. Both end up imported beside spawn.ini, which is where
 * probe() and Scenario= look.
 */
async function prepareMap() {
    const status = $('sk-map-info');
    if (skMap.mode === 'local' && skMap.bytes) {
        $('sk-map-name').textContent = skMap.name;
        status.textContent = '本地地图已就绪：' + skMap.name;
        return skMap.name;
    }

    const seed = Math.floor(Math.random() * 65535);
    status.textContent = '正在生成随机地图…';
    const made = await engine.generate_map(buildSed(seed));
    const report = JSON.parse(made.report);
    const bytes = made.bytes;
    const name = `rm_${report.seed}.map`;
    engine.import_spawn_file(name, bytes);

    // probe() with the map name validates it and reports its start positions.
    const probe = JSON.parse(engine.probe(name));
    lastProbe = probe;
    const max = probe.max_start_waypoints ?? report.players;
    skMap = { mode: 'random', name, players: report.players, bytes, report, max };
    $('sk-map-name').textContent = `随机地图 ${report.seed}`;
    status.innerHTML =
        `种子 ${report.seed} · ${report.players} 人 · 启动位 ${max} · ` +
        `大小 ${(report.byte_length / 1024).toFixed(0)} KB`;
    return name;
}

/** Make sure an AI row has a start the map can hold. */
function fitRowsToMap(mapPlayers) {
    const wanted = Math.min(skRows.length, mapPlayers);
    if (skRows.length > wanted) skRows = skRows.slice(0, wanted);
}

$('sk-map-file')?.addEventListener('change', async event => {
    const file = event.target.files?.[0];
    if (!file) return;
    const bytes = new Uint8Array(await file.arrayBuffer());
    skMap = { mode: 'local', name: file.name, bytes, players: 8 };
    $('sk-map-name').textContent = file.name;
    $('sk-map-info').textContent = `本地地图 ${file.name} · ${(bytes.length / 1024).toFixed(0)} KB`;
});

$('sk-random')?.addEventListener('click', () => {
    skMap = { mode: 'random', name: '', players: 2, bytes: null };
    $('sk-map-name').textContent = '随机地图（开局时生成）';
    $('sk-map-info').textContent = '每次开局按下面的选项生成一张新地图。';
});

/** Build the launch file and start it in this page. */
async function startSkirmish() {
    const boot = $('boot');
    const step = $('boot-step');
    const bar = $('boot-bar');
    boot.hidden = false;
    bar.style.width = '20%';
    step.textContent = '准备地图…';

    let mapName;
    try {
        mapName = await prepareMap();
        fitRowsToMap(skMap.max ?? 8);
    } catch (error) {
        boot.hidden = true;
        $('sk-map-info').innerHTML =
            `<span style="color:var(--err)">地图生成失败：${esc(String(error?.message ?? error))}</span>`;
        return;
    }

    bar.style.width = '60%';
    step.textContent = '准备开局…';
    const ai = skRows.filter(row => !row.me);
    const lines = [
        '[Settings]',
        'PlayerCount=1',
        `Name=${myName()}`,
        'IsSinglePlayer=no',
        `Scenario=${mapName}`,
        `GameMode=${lastProbe?.game_modes?.[0]?.id ?? 1}`,
        `GameSpeed=${$('sk-speed').value}`,
        `AIPlayers=${ai.length}`,
        `DifficultyModeHuman=${Number($('difficulty')?.value ?? 1)}`,
        `Seed=${Math.floor(Math.random() * 2147483647)}`,
        `Credits=${$('sk-money').value}`,
        `UnitCount=${$('sk-units').value}`,
        `TechLevel=${$('sk-tech').value}`,
        `ShortGame=${$('sk-short').checked ? 'Yes' : 'No'}`,
        `Bases=${$('sk-bases').checked ? 'Yes' : 'No'}`,
        `BridgeDestroy=${$('sk-bridges').checked ? 'Yes' : 'No'}`,
        `Superweapons=${$('sk-super').checked ? 'Yes' : 'No'}`,
        `BuildOffAlly=${$('sk-ally').checked ? 'Yes' : 'No'}`,
        `Crates=${$('sk-crates').checked ? 'Yes' : 'No'}`,
        `MCVRedeploy=${$('sk-mcv').checked ? 'Yes' : 'No'}`,
        `FogOfWar=${$('sk-fog').checked ? 'Yes' : 'No'}`,
        `MultiEngineer=${$('sk-engineer').checked ? 'Yes' : 'No'}`,
        `HarvesterTruce=${$('sk-truce').checked ? 'Yes' : 'No'}`,
        `AlliesAllowed=${$('sk-allies').checked ? 'Yes' : 'No'}`,
        'SpecialHouseIsAlly=No',
        `Side=${COUNTRIES.findIndex(([id]) => id === skRows[0].country)}`,
        `Color=${skRows[0].color}`,
        '',
        '[HouseHandicaps]',
    ];
    // AI rows are Multi2.., their difficulty 0 hard / 1 normal / 2 easy.
    ai.forEach((row, i) => lines.push(`Multi${i + 2}=${row.difficulty}`));
    lines.push('', '[HouseCountries]');
    ai.forEach((row, i) => {
        if (row.country !== 'random') lines.push(`Multi${i + 2}=${row.country}`);
    });
    lines.push('', '[HouseColors]');
    ai.forEach((row, i) => {
        if (row.color > 0) lines.push(`Multi${i + 2}=${row.color}`);
    });

    bar.style.width = '85%';
    try {
        if (engine.can_start_spawn?.() === false) throw new Error('引擎正在运行，请刷新页面');
        const canvas = $('game');
        engine.start_spawn(canvas, engineStatus, lines.join('\n'));
        canvas.hidden = false;
        canvas.focus();
        boot.hidden = true;
        document.body.style.overflow = 'hidden';
    } catch (error) {
        boot.hidden = true;
        $('sk-map-info').innerHTML =
            `<span style="color:var(--err)">开局失败：${esc(String(error?.message ?? error))}</span>`;
    }
}

$('sk-start')?.addEventListener('click', () => void startSkirmish());

// -------------------------------------------------------------- create ---
$('create-room').addEventListener('click', () => {
    // Creating a room needs a game session; point the player at the launcher,
    // which creates it through the engine's own lobby flow.
    window.open('/', '_blank', 'noopener');
});
$('quick-join').addEventListener('click', () => {
    const open = last.rooms.find(room => !room.started && !room.full && !room.password);
    if (open) {
        localStorage.setItem('vera20k-join', open.name);
        window.open('/', '_blank', 'noopener');
    } else {
        $('quick-join').textContent = '暂无空房';
        setTimeout(() => { $('quick-join').textContent = '▸ 一键加入'; }, 1600);
    }
});

// --------------------------------------------------------------- start ---
addChat('', '欢迎来到 ' + location.host, true);
void resumeAccount().then(() => joinChat()).then(ok => {
    if (!ok) { addChat('', '聊天不可用：未取到会话', true); return; }
    addChat('', '已作为访客加入大厅', true);
});
// The live feed pushes the room list and this session's events, so the page
// needs no poll interval. A first HTTP read fills the table before the socket
// opens, and a slow fallback read covers a feed that cannot connect.
void refresh();
// Start the engine at once: the single-player tab then opens instantly, and a
// player who came to play waits less.
void warmEngine();
connectFeed();
