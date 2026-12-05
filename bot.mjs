import { execFile, spawn } from 'node:child_process';
import { promisify } from 'node:util';
import { createWriteStream, existsSync, readFileSync, unlinkSync, writeFileSync } from 'node:fs';
import { createHash, randomUUID, timingSafeEqual } from 'node:crypto';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { mkdir, open, rename, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { ActionRowBuilder, ButtonBuilder, ButtonStyle, Client, escapeMarkdown, GatewayIntentBits, ChannelType, MessageFlags, PermissionFlagsBits, SlashCommandBuilder } from 'discord.js';
import { AudioPlayerStatus, VoiceConnectionStatus, StreamType, createAudioPlayer, createAudioResource, entersState, joinVoiceChannel } from '@discordjs/voice';
import ffmpeg from '@ffmpeg-installer/ffmpeg';

const token = process.env.DISCORD_TOKEN;
let guildId = process.env.DISCORD_GUILD_ID;
const normalizeName = name => name.normalize('NFKC').trim().toLowerCase();
if (!token || (guildId && !/^\d{17,20}$/.test(guildId))) {
  console.error('Missing bot token or invalid server ID.');
  process.exit(1);
}
const commands = [
  new SlashCommandBuilder().setName('play').setDescription('شغّل رابط يوتيوب أو ساوند كلاود أو ملفاً صوتياً')
    .addStringOption(option => option.setName('link').setDescription('رابط الأغنية').setMaxLength(500))
    .addAttachmentOption(option => option.setName('file').setDescription('ملف الأغنية')),
  new SlashCommandBuilder().setName('queue').setDescription('اعرض طابور الأغاني'),
  new SlashCommandBuilder().setName('nowplaying').setDescription('اعرض الأغنية الحالية ورابط المشغّل'),
  new SlashCommandBuilder().setName('join').setDescription('أدخل البوت للروم الصوتي'),
  new SlashCommandBuilder().setName('skip').setDescription('تخطّ الأغنية الحالية'),
  new SlashCommandBuilder().setName('volume').setDescription('غيّر مستوى الصوت')
    .addIntegerOption(option => option.setName('level').setDescription('مستوى الصوت من 0 إلى 100')
      .setMinValue(0).setMaxValue(100).setRequired(true)),
  new SlashCommandBuilder().setName('loop').setDescription('كرّر الأغنية أو الطابور')
    .addStringOption(option => option.setName('mode').setDescription('وضع التكرار').setRequired(true)
      .addChoices({ name: 'الأغنية الحالية', value: 'track' }, { name: 'الطابور', value: 'queue' },
        { name: 'إيقاف التكرار', value: 'off' })),
  ...[['forward', 'قدّم الأغنية'], ['rewind', 'رجّع الأغنية']].map(([name, description]) =>
    new SlashCommandBuilder().setName(name).setDescription(description)
      .addIntegerOption(option => option.setName('seconds').setDescription('عدد الثواني (الافتراضي 10)')
        .setMinValue(1).setMaxValue(1799))),
  new SlashCommandBuilder().setName('replay').setDescription('أعد الأغنية من البداية'),
  new SlashCommandBuilder().setName('pause').setDescription('أوقف الأغنية مؤقتاً'),
  new SlashCommandBuilder().setName('resume').setDescription('كمّل الأغنية'),
  new SlashCommandBuilder().setName('stop').setDescription('أوقف التشغيل وأخرج البوت'),
];
const client = new Client({ intents: [GatewayIntentBits.Guilds, GatewayIntentBits.GuildVoiceStates] });
const maxSize = 25 * 1024 * 1024;
const control = process.env.MUSIC_BOT_CONTROL;
const voicePermissions = [PermissionFlagsBits.ViewChannel, PermissionFlagsBits.Connect, PermissionFlagsBits.Speak];
let session;
let desktopVolume = 100;
let installer;
const toolsEnv = { ...process.env };
delete toolsEnv.DISCORD_TOKEN;

function musicLink(input) {
  let url;
  try { url = new URL(input); } catch { return null; }
  if (url.protocol !== 'https:' || url.port || url.username || url.password) return null;
  let id;
  if (url.hostname === 'youtu.be') {
    id = url.pathname.slice(1);
  } else if (['youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com'].includes(url.hostname)) {
    id = url.pathname === '/watch' ? url.searchParams.get('v') : url.pathname.match(/^\/shorts\/([^/]+)\/?$/)?.[1];
  }
  if (id && /^[\w-]{11}$/.test(id)) {
    return { url: 'https://www.youtube.com/watch?v=' + id, name: 'YouTube • ' + id, link: true };
  }
  if (['soundcloud.com', 'www.soundcloud.com'].includes(url.hostname) &&
      /^\/[\w-]+\/[\w-]+\/?$/.test(url.pathname) && !url.pathname.startsWith('/redirect/')) {
    return { url: 'https://soundcloud.com' + url.pathname, name: 'SoundCloud • ' + url.pathname.split('/')[2], link: true };
  }
  return null;
}

async function downloadTool(path) {
  const base = 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/';
  const asset = process.arch === 'arm64' ? 'yt-dlp_arm64.exe' : 'yt-dlp.exe';
  const signal = AbortSignal.timeout(90_000);
  const [binary, checksums] = await Promise.all([
    fetch(base + asset, { signal }),
    fetch(base + 'SHA2-512SUMS', { signal }),
  ]);
  if (!binary.ok || !checksums.ok) throw new Error('yt-dlp download failed');
  const checksum = (await checksums.text()).split(/\r?\n/).find(line => line.trim().split(/\s+/)[1] === asset)?.split(/\s+/)[0];
  const data = Buffer.from(await binary.arrayBuffer());
  if (!checksum || createHash('sha512').update(data).digest('hex') !== checksum) {
    throw new Error('yt-dlp checksum mismatch');
  }
  const partial = path + '.' + process.pid + '.tmp';
  try {
    await writeFile(partial, data);
    await rename(partial, path);
  } finally {
    await rm(partial, { force: true });
  }
}

async function getTool() {
  const path = join(process.cwd(), 'yt-dlp.exe');
  if (!existsSync(path)) {
    installer ??= downloadTool(path).finally(() => { installer = undefined; });
    await installer;
  }
  return path;
}

const audioFormat = 'bestaudio[protocol=https][ext=webm]/bestaudio[protocol=https]';
const cacheLimit = 64 * 1024 * 1024;
const audioCache = new Map();
const streamingAttachment = /\.(mp3|wav|ogg|opus|flac|aac|webm)$/i;

function cachedAudio(tool, url) {
  const previous = audioCache.get(url);
  if (previous && !previous.error) {
    audioCache.delete(url);
    audioCache.set(url, previous);
    return previous;
  }
  if (previous) releaseAudio(url);
  const path = join(tmpdir(), 'duck-studio-' + process.pid + '-' + randomUUID() + '.audio');
  writeFileSync(path, '', { flag: 'wx' });
  const abort = new AbortController();
  const entry = { path, abort, complete: false, error: null, playable: false };
  audioCache.set(url, entry);
  while (audioCache.size > 4) {
    const stale = [...audioCache.keys()].find(key => key !== url && key !== session?.current?.url);
    if (!stale) break;
    releaseAudio(stale);
  }
  const loader = startDownloader(tool, { url }, abort.signal);
  async function* bounded(stream) {
    let bytes = 0;
    for await (const data of stream) {
      entry.firstBytesAt ??= performance.now();
      bytes += data.length;
      if (bytes > cacheLimit) throw new Error('Temporary audio limit exceeded');
      yield data;
    }
  }
  const output = pipeline(loader.stream, bounded, createWriteStream(path), { signal: abort.signal });
  entry.finished = Promise.all([loader.completion, output]).then(() => { entry.playable = true; }, error => {
    entry.error = error;
    abort.abort();
  }).finally(() => { entry.complete = true; });
  return entry;
}

function releaseAudio(url) {
  const entry = audioCache.get(url);
  if (!entry) return;
  audioCache.delete(url);
  entry.abort.abort();
  void entry.finished.then(() => rm(entry.path, { force: true, maxRetries: 2, retryDelay: 150 })).catch(() => {});
}

async function* followAudio(entry, signal) {
  const file = await open(entry.path, 'r');
  try {
    for (;;) {
      signal.throwIfAborted();
      if (entry.error) throw entry.error;
      const data = Buffer.allocUnsafe(64 * 1024);
      const { bytesRead } = await file.read(data);
      if (bytesRead) yield data.subarray(0, bytesRead);
      else if (entry.complete) return;
      else await delay(20, undefined, { signal });
    }
  } finally {
    await file.close();
  }
}

function startDownloader(path, track, signal) {
  const loader = spawn(path, [
    '--ignore-config', '--no-plugin-dirs', '--no-playlist',
    '--cache-dir', join(process.cwd(), 'extractor-cache'),
    '--socket-timeout', '15', '--retries', '1', '--fragment-retries', '1',
    '--js-runtimes', 'node:' + process.execPath,
    '--format', audioFormat, '-o', '-', '--', track.url,
  ], { stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true, env: toolsEnv });
  const kill = () => loader.kill();
  const timer = setTimeout(kill, 60_000);
  const onFirstBytes = () => clearTimeout(timer);
  loader.stdout.once('readable', onFirstBytes);
  signal.addEventListener('abort', kill, { once: true });
  const completion = new Promise((resolve, reject) => {
    loader.once('error', reject);
    loader.once('close', code => {
      clearTimeout(timer);
      signal.removeEventListener('abort', kill);
      if (code === 0 || signal.aborted) resolve();
      else reject(new Error('Link extractor failed'));
    });
  });
  return { stream: loader.stdout, completion };
}
function reportStatus(status) {
  if (process.env.MUSIC_BOT_STATUS_FILE) {
    writeFileSync(process.env.MUSIC_BOT_STATUS_FILE, status);
  }
}

function canJoin(channel) {
  return channel?.type === ChannelType.GuildVoice && channel.permissionsFor(client.user)?.has(voicePermissions);
}

const runFile = promisify(execFile);

async function searchYouTube(query) {
  const tool = await getTool();
  const { stdout } = await runFile(tool, [
    '--ignore-config', '--no-plugin-dirs', '--flat-playlist', '--dump-single-json',
    '--socket-timeout', '8', '--retries', '0', '--', 'ytsearch8:' + query,
  ], { windowsHide: true, env: toolsEnv, timeout: 20_000, maxBuffer: 2 * 1024 * 1024 });
  const clean = value => String(value ?? '').replace(/[\r\n\t]/g, ' ').slice(0, 180);
  return (JSON.parse(stdout).entries ?? []).filter(entry => entry && /^[\w-]{11}$/.test(entry.id))
    .slice(0, 8).map(entry => {
      const title = clean(entry.title) || 'YouTube video';
      const details = [clean(entry.channel || entry.uploader), clean(entry.duration_string)].filter(Boolean);
      return { id: entry.id, title, duration: Number(entry.duration) || 0, label: [title, ...details].join(' • ') };
    });
}

function startDesktopControls(guild, ownerId) {
  if (!control) return;
  let lastSnapshot = '';
  let busy = false;
  let result = '';
  const request = control + '.request';
  const avatarDirectory = control + '.avatars';
  const avatarRequests = new Map();
  let activeAvatarRequests = 0;
  const gainFile = control + '.gain';
  let lastGain = '';
  let searching = false;
  let entries = [];
  const searchFile = control + '.search';
  const warmFile = control + '.warm';
  let warmedUrl;
  let searchWarmUrls = new Set();
  let nextWarmUrl;
  let nextSnapshot = 0;
  const queueIds = new WeakMap();
  let queueSequence = 0;
  function queueId(track) {
    if (!queueIds.has(track)) queueIds.set(track, String(++queueSequence));
    return queueIds.get(track);
  }
  function userVoice() {
    return guild.voiceStates.cache.get(ownerId);
  }

  function cacheAvatar(url) {
    const retryAt = avatarRequests.get(url);
    if (activeAvatarRequests >= 4 || (retryAt !== undefined && retryAt > Date.now())) return;
    const name = createHash('sha256').update(url, 'utf8').digest('hex') + '.png';
    const target = join(avatarDirectory, name);
    if (existsSync(target)) return;
    const address = new URL(url);
    if (address.protocol !== 'https:' || address.hostname !== 'cdn.discordapp.com') return;
    avatarRequests.set(url, Infinity);
    activeAvatarRequests++;
    void (async () => {
      const signal = AbortSignal.timeout(4500);
      const response = await fetch(address, { signal, redirect: 'error' });
      if (!response.ok || !response.headers.get('content-type')?.startsWith('image/')) {
        throw new Error('Discord avatar unavailable');
      }
      const bytes = Buffer.from(await response.arrayBuffer());
      if (!bytes.length || bytes.length > 128 * 1024) throw new Error('Unexpected avatar size');
      await mkdir(avatarDirectory, { recursive: true });
      await writeFile(target + '.tmp', bytes);
      await rename(target + '.tmp', target);
      avatarRequests.delete(url);
    })().catch(() => {
      avatarRequests.set(url, Date.now() + 8000);
    }).finally(() => { activeAvatarRequests--; });
  }

  function publish() {
    const occupied = new Set(guild.voiceStates.cache.filter(voice => !voice.member?.user.bot).map(voice => voice.channelId));
    const rooms = [...guild.channels.cache.values()].filter(canJoin).sort((a, b) =>
      Number(occupied.has(b.id)) - Number(occupied.has(a.id)) || a.position - b.position);
    const owner = userVoice();
    const ownRoom = canJoin(owner?.channel) ? owner.channelId : '-';
    const track = session?.current;
    const player = track ? [
      track.url.match(/^https:\/\/www\.youtube\.com\/watch\?v=([\w-]{11})$/)?.[1] ?? '',
      track.name.replace(/[\r\n\t]/g, ' '), session.player.state.status, Math.floor(position(session)), track.duration ?? 0, session.loop,
    ].join('\t') : '';
    const snapshot = [
      session?.channelId ?? '-', result, ownRoom, player,
      ...rooms.map(room => [
        room.id, room.name, ...[...room.members.values()]
          .sort((a, b) => Number(a.user.bot) - Number(b.user.bot) || a.displayName.localeCompare(b.displayName))
          .flatMap(member => {
            const avatar = member.displayAvatarURL({ extension: 'png', size: 64, forceStatic: true });
            cacheAvatar(avatar);
            return [member.displayName + (member.user.bot ? ' (bot)' : ''), avatar];
          }),
      ].map(value => value.replace(/[\r\n\t]/g, ' ')).join('\t')),
      ...(session?.queue ?? []).map(track => ['Q', queueId(track), track.name.replace(/[\r\n\t]/g, ' ')].join('\t')),
    ].join('\n');
    if (snapshot !== lastSnapshot) {
      writeFileSync(control + '.voice', snapshot);
      lastSnapshot = snapshot;
    }
  }

  async function runSearch() {
    if (searching || !existsSync(searchFile)) return;
    searching = true;
    try {
      const query = readFileSync(searchFile, 'utf8').replace(/^\uFEFF/, '').trim().slice(0, 120);
      unlinkSync(searchFile);
      entries = query ? await searchYouTube(query) : [];
      searchWarmUrls = new Set(entries.slice(0, 2).map(entry => 'https://www.youtube.com/watch?v=' + entry.id));
      const predicted = searchWarmUrls;
      if (predicted.size) void getTool().then(tool => {
        if (searchWarmUrls !== predicted) return;
        for (const url of predicted) cachedAudio(tool, url);
      }).catch(() => {});
      await writeFile(control + '.results.tmp', ['ok', ...entries.map(entry => entry.id + '\t' + entry.label)].join('\n'));
    } catch {
      entries = [];
      await writeFile(control + '.results.tmp', 'error');
    } finally {
      try { await rename(control + '.results.tmp', control + '.results'); }
      finally { searching = false; }
    }
  }

  function prepareNext() {
    const current = session?.current;
    if (!current || session.player.state.status !== AudioPlayerStatus.Playing) return;
    const upcoming = upcomingTrack(session);
    const url = upcoming?.link ? upcoming.url : undefined;
    if (url === nextWarmUrl) return;
    nextWarmUrl = url;
    if (!url || url === current.url) return;
    void getTool().then(tool => {
      if (nextWarmUrl === url && session?.current === current) cachedAudio(tool, url);
    }).catch(() => {});
  }

  function warmTrack(id) {
    const url = 'https://www.youtube.com/watch?v=' + id;
    if (warmedUrl && warmedUrl !== url && !searchWarmUrls.has(warmedUrl) &&
        warmedUrl !== nextWarmUrl && warmedUrl !== session?.current?.url &&
        !audioCache.get(warmedUrl)?.playable) releaseAudio(warmedUrl);
    warmedUrl = url;
    void getTool().then(tool => {
      if (warmedUrl === url) cachedAudio(tool, url);
    }).catch(() => {});
  }

  setInterval(async () => {
    void runSearch().catch(error => console.error('Search output failed:', error.code ?? error.name));
    if (busy) return;
    if (existsSync(warmFile)) {
      try {
        const id = readFileSync(warmFile, 'utf8').replace(/^\uFEFF/, '').trim();
        unlinkSync(warmFile);
        if (entries.some(entry => entry.id === id)) warmTrack(id);
      } catch { /* A hover hint can be skipped. */ }
    }
    if (existsSync(gainFile)) {
      try {
        const gain = readFileSync(gainFile, 'utf8').replace(/^\uFEFF/, '').trim();
        if (gain !== lastGain && /^(100|[1-9]?\d)$/.test(gain)) {
          lastGain = gain;
          desktopVolume = Number(gain);
          if (session) setVolume(session, desktopVolume);
        }
      } catch { /* Retry on the next update. */ }
    }
    if (!existsSync(request)) {
      if (Date.now() >= nextSnapshot) {
        nextSnapshot = Date.now() + 500;
        prepareNext();
        try { publish(); } catch { /* The launcher may have closed. */ }
      }
      return;
    }
    busy = true;
    result = '';
    try {
      const command = readFileSync(request, 'utf8').replace(/^\uFEFF/, '').trim();
      if (/^(play|enqueue) [\w-]{11}$/.test(command)) {
        const [action, id] = command.split(' ');
        const add = action === 'enqueue';
        const choice = entries.find(entry => entry.id === id);
        if (!choice) {
          result = 'Search again to select a video.';
        } else {
          const channel = userVoice()?.channel;
          if (!canJoin(channel) || (session && session.channelId !== channel.id)) {
            result = 'Join the bot’s voice channel first.';
          } else if (session && (add || !session.current) && session.queue.length >= 20) {
            result = 'The queue is full.';
          } else {
            const state = session ?? connect(guild, channel);
            const track = desktopSong(choice, entries, () => { result = "Couldn't play that YouTube video."; });
            if (add) {
              state.queue.push(track);
              result = 'Added to queue: ' + choice.title;
              next(state);
            } else {
              if (warmedUrl && warmedUrl !== track.url && warmedUrl !== state.current?.url &&
                  warmedUrl !== nextWarmUrl && !audioCache.get(warmedUrl)?.playable) {
                releaseAudio(warmedUrl);
                warmedUrl = undefined;
              }
              state.queue.unshift(track);
              result = 'Starting: ' + choice.title;
              if (state.current) advance(state, state.current);
              else next(state);
            }
          }
        }
      } else if (command === 'queue-clear') {
        if (session) session.queue.length = 0;
      } else if (/^queue-(up|down|remove) \d+$/.test(command)) {
        const [operation, target] = command.split(' ');
        const queue = session?.queue;
        if (queue) {
          const index = queue.findIndex(track => queueId(track) === target);
          if (index >= 0) {
            if (operation === 'queue-remove') queue.splice(index, 1);
            else {
              const nextIndex = index + (operation === 'queue-up' ? -1 : 1);
              if (nextIndex >= 0 && nextIndex < queue.length)
                [queue[index], queue[nextIndex]] = [queue[nextIndex], queue[index]];
            }
          }
        }
      } else if (/^seek \d{1,4}$/.test(command)) {
        const track = session?.current;
        if (track?.duration > 0) {
          const lastSecond = Math.max(0, Math.min(1800, Math.ceil(track.duration)) - 1);
          restartTrack(session, Math.min(lastSecond, Number(command.slice(5))));
        }
      } else if (['pause-toggle', 'skip-track', 'replay-track', 'loop-track'].includes(command)) {
        const track = session?.current;
        if (track) {
          if (command === 'skip-track') {
            if (!skipTrack(session)) result = 'No next song. The current song will keep playing.';
          }
          else if (command === 'loop-track') session.loop = session.loop === 'track' ? 'off' : 'track';
          else if (command === 'replay-track') restartTrack(session, 0);
          else if (session.player.state.status === AudioPlayerStatus.Paused) session.player.unpause();
          else session.player.pause();
        }
      } else if (command === 'leave') {
        if (session) close(session);
        warmedUrl = nextWarmUrl = undefined;
        result = 'Left voice';
      } else if (/^(join|move) \d{17,20}$/.test(command)) {
        const [action, id] = command.split(' ');
        const channel = guild.channels.cache.get(id);
        if (!canJoin(channel)) throw new Error('Room unavailable');
        const state = session ?? connect(guild, channel);
        if (state.channelId !== id &&
            (action !== 'move' || !state.connection.rejoin({ channelId: id }))) {
          throw new Error('Could not move');
        }
        const deadline = Date.now() + 20_000;
        while (guild.voiceStates.cache.get(client.user.id)?.channelId !== id ||
            state.connection.state.status !== VoiceConnectionStatus.Ready) {
          if (session !== state || Date.now() >= deadline) throw new Error('Voice connection timed out');
          await delay(75);
        }
        result = 'Joined voice';
      }
    } catch {
      result = "Couldn't join voice. Try again.";
    } finally {
      try { publish(); } catch { /* The launcher may have closed. */ }
      try { unlinkSync(request); } catch { /* The launcher may have closed. */ }
      busy = false;
    }
  }, 75).unref();
}

function setVolume(state, level) {
  state.volume = level;
  state.player.state.resource?.volume?.setVolume(level / 100);
}

function close(state) {
  if (session !== state) return;
  session = undefined;
  clearTimeout(state.reconnectTimer);
  state.current?.abort.abort();
  for (const url of audioCache.keys()) releaseAudio(url);
  state.player.stop(true);
  if (state.connection.state.status !== VoiceConnectionStatus.Destroyed) state.connection.destroy();
}

function desktopSong(choice, searchResults, onError) {
  return {
    name: choice.title, duration: choice.duration, url: 'https://www.youtube.com/watch?v=' + choice.id,
    link: true, videoId: choice.id, searchResults, onError,
  };
}

function upcomingTrack(state, track = state.current) {
  if (state.queue.length) return state.queue[0];
  const results = track?.searchResults;
  const index = results?.findIndex(result => result.id === track.videoId) ?? -1;
  const following = index >= 0 ? results[index + 1] : undefined;
  return following ? desktopSong(following, results, track.onError) : undefined;
}

function skipTrack(state) {
  const track = state.current;
  if (!track) return false;
  const upcoming = upcomingTrack(state);
  if (state.loop === 'track') {
    state.loop = 'off';
    if (!upcoming) {
      advance(state, track);
      return true;
    }
  }
  if (!upcoming) return false;
  if (!state.queue.length) state.queue.push(upcoming);
  advance(state, track);
  return true;
}

function advance(state, track, repeat = false) {
  if (session !== state || !track || state.current !== track) return;
  state.current = undefined;
  track.abort.abort();
  state.player.stop(true);
  if (repeat && state.loop !== 'off') {
    const entry = { name: track.name, url: track.url, link: track.link, duration: track.duration, interaction: track.interaction, onError: track.onError,
      videoId: track.videoId, searchResults: track.searchResults };
    if (state.loop === 'track') state.queue.unshift(entry);
    else state.queue.push(entry);
  } else if (repeat && !state.queue.length) {
    const following = upcomingTrack(state, track);
    if (following) state.queue.push(following);
  }
  next(state);
}

function next(state) {
  if (session !== state || !state.ready || state.current) return;
  const track = state.queue.shift();
  if (!track) return;
  startTrack(state, track);
}

function startTrack(state, entry, offset = 0, pauseOnStart = false) {
  const track = { ...entry, offset, pauseOnStart, abort: new AbortController(), startedAt: performance.now() };
  state.current = track;
  track.completion = play(state, track);
  void track.completion.catch(error => {
    if (track.abort.signal.aborted) return;
    fail(state, track, error);
  });
}

function position(state) {
  const track = state.current;
  const resource = state.player.state.resource;
  const elapsed = resource?.metadata === track ? resource.playbackDuration / 1000 : 0;
  return Math.min(1799, track.offset + elapsed);
}

function restartTrack(state, offset) {
  const track = state.current;
  const paused = track.pauseOnStart || state.player.state.status === AudioPlayerStatus.Paused;
  state.current = undefined;
  track.abort.abort();
  state.player.stop(true);
  startTrack(state, track, offset, paused);
}

function fail(state, track, error) {
  if (session !== state || state.current !== track) return;
  console.error('Playback failed:', error.code ?? error.name);
  void notice(track, track.link ? 'تعذّر تشغيل الرابط. جرّب رابط مقطع عام آخر.' : 'تعذّر تشغيل الملف الصوتي.');
  advance(state, track);
}

function notice(track, content) {
  if (track.interaction) return track.interaction.followUp({ content, flags: MessageFlags.Ephemeral }).catch(() => {});
  track.onError?.();
}

async function* attachmentChunks(track, signal) {
  const response = await fetch(track.url, {
    signal: AbortSignal.any([signal, AbortSignal.timeout(30_000)]), redirect: 'error',
  });
  if (!response.ok || !response.body) throw new Error('Download failed');
  let size = 0;
  for await (const chunk of response.body) {
    size += chunk.length;
    if (size > maxSize) throw new Error('Attachment too large');
    yield chunk;
  }
}

async function play(state, track) {
  const signal = track.abort.signal;
  const tool = track.link ? await getTool() : undefined;
  signal.throwIfAborted();
  if (tool) {
    const entry = cachedAudio(tool, track.url);
    track.audioEntry = entry;
    track.audioSource = entry.playable ? 'cache-ready' : 'streaming';
    if (track.offset && !entry.complete) {
      await Promise.race([entry.finished, delay(1000, undefined, { signal })]);
    }
    signal.throwIfAborted();
    if (entry.error) throw entry.error;
    await decodeTrack(state, track, entry.playable ? undefined : Readable.from(followAudio(entry, signal)),
      entry.playable ? entry.path : undefined);
  } else {
    track.audioSource = 'attachment';
    const chunks = attachmentChunks(track, signal);
    if (streamingAttachment.test(track.name)) {
      await decodeTrack(state, track, Readable.from(chunks));
    } else {
      const buffered = [];
      for await (const chunk of chunks) buffered.push(chunk);
      await decodeTrack(state, track, Readable.from(buffered));
    }
  }
}

async function decodeTrack(state, track, attachment, localAudio) {
  const signal = track.abort.signal;
  signal.throwIfAborted();
  const decoder = spawn(ffmpeg.path, [
    '-hide_banner', '-loglevel', 'error',
    '-format_whitelist', 'mp3,wav,ogg,flac,mov,aac,matroska,webm',
    ...(localAudio ? [
      '-protocol_whitelist', 'file,pipe', '-ss', String(track.offset), '-i', localAudio,
    ] : ['-protocol_whitelist', 'pipe',
      ...(track.link ? ['-probesize', '262144', '-analyzeduration', '750000'] : []),
      '-i', 'pipe:0', '-ss', String(track.offset)]),
    '-vn', '-t', String(1800 - track.offset),
    '-c:a', 'pcm_s16le', '-ar', '48000', '-ac', '2', '-f', 's16le', 'pipe:1',
  ], { stdio: [localAudio ? 'ignore' : 'pipe', 'pipe', 'ignore'], windowsHide: true, env: toolsEnv });
  const kill = () => decoder.kill();
  signal.addEventListener('abort', kill, { once: true });
  const exit = new Promise((resolve, reject) => {
    decoder.once('error', reject);
    decoder.once('close', code => {
      signal.removeEventListener('abort', kill);
      if (code === 0 || signal.aborted) resolve();
      else reject(new Error('FFmpeg decode failed'));
    });
  });
  const input = localAudio ? undefined : pipeline(attachment, decoder.stdin, { signal }).catch(error => {
    if (error.code !== 'EPIPE' && error.code !== 'ERR_STREAM_PREMATURE_CLOSE') throw error;
  });
  const completion = Promise.all([exit, input]);
  try {
    const resource = createAudioResource(decoder.stdout, {
      inputType: StreamType.Raw, inlineVolume: true, metadata: track,
    });
    resource.volume.setVolume(state.volume / 100);
    state.player.play(resource);
  } catch (error) {
    void completion.catch(() => {});
    throw error;
  }
  await completion;
}

function playerCard(state) {
  const track = state.current;
  const status = state.player.state.status;
  const label = status === AudioPlayerStatus.Playing ? 'شغّالة الآن' :
    status === AudioPlayerStatus.Paused || track.pauseOnStart ? 'متوقفة مؤقتاً' : 'جاري تجهيز الأغنية';
  const row = new ActionRowBuilder().addComponents(
    new ButtonBuilder().setCustomId('duck-pause').setLabel('إيقاف / متابعة').setStyle(ButtonStyle.Secondary),
    new ButtonBuilder().setCustomId('duck-loop').setLabel(state.loop === 'track' ? 'إلغاء التكرار' : 'تكرار').setStyle(
      state.loop === 'track' ? ButtonStyle.Primary : ButtonStyle.Secondary),
    new ButtonBuilder().setCustomId('duck-skip').setLabel('Skip').setStyle(ButtonStyle.Secondary),
  );
  return {
    content: '**Duck Studio · ' + label + '**\n' + escapeMarkdown(track.name.slice(0, 300)),
    components: [row],
    allowedMentions: { parse: [] },
    flags: MessageFlags.SuppressEmbeds,
  };
}

const playerMessages = new Map();

function playerChannels(guild, voiceId) {
  const rooms = guild.channels.cache;
  const canSend = channel => channel?.isSendable() && channel.permissionsFor(client.user)?.has([
    PermissionFlagsBits.ViewChannel, PermissionFlagsBits.SendMessages,
  ]);
  const commandRooms = rooms.filter(channel => channel.type === ChannelType.GuildText &&
    ['botcommand', 'botcommands', 'cmd'].includes(normalizeName(channel.name).replace(/[^a-z]/g, '')) &&
    canSend(channel));
  if (commandRooms.size) return [...commandRooms.values()];
  const voice = rooms.get(voiceId);
  return canSend(voice) ? [voice] : [];
}

function startDiscordPlayer(guild) {
  let busy = false;
  const retries = new Map();
  setInterval(async () => {
    if (busy) return;
    const state = session;
    const payload = state?.current ? playerCard(state) : undefined;
    const channels = payload ? playerChannels(guild, state.channelId) : [];
    const activeIds = new Set(channels.map(channel => channel.id));
    const signature = payload ? JSON.stringify(payload) : undefined;
    busy = true;
    try {
      await Promise.all([
        ...[...playerMessages].filter(([id]) => !activeIds.has(id)).map(async ([id, { message }]) => {
          playerMessages.delete(id);
          await message.edit({ content: '**Duck Studio** · توقف التشغيل في هذا الروم.', components: [] }).catch(() => {});
        }),
        ...channels.map(async channel => {
          const id = channel.id;
          const previous = playerMessages.get(id);
          if (previous?.signature === signature || Date.now() < (retries.get(id) ?? 0)) return;
          try {
            let message = previous?.message;
            if (message) {
              try { await message.edit(payload); }
              catch (error) {
                if (error.code !== 10008) throw error;
                message = undefined;
              }
            }
            message ??= await channel.send(payload);
            playerMessages.set(id, { message, signature });
            retries.delete(id);
          } catch (error) {
            retries.set(id, Date.now() + 30_000);
            console.error('Discord player update failed:', error.code ?? error.name);
          }
        }),
      ]);
    } finally { busy = false; }
  }, 750).unref();
}

const remotePage = `<!doctype html><html lang="en"><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Bin Fahad – Duck Studio</title>
<style>
body{background:#151418;color:#faf4e8;font:17px system-ui;max-width:36rem;margin:12vh auto;padding:0 1.25rem}
main{background:#242127;border:1px solid #524a45;border-radius:1rem;padding:1.5rem}
form{display:flex;gap:.5rem;margin-top:1rem}input{min-width:0;flex:1;padding:.7rem;font:inherit;border-radius:.5rem}
button{background:#f0d278;color:#231b0d;border:0;border-radius:.5rem;padding:.65rem .85rem;margin:.2rem;font:inherit;cursor:pointer}
button:disabled{opacity:.65}#status{min-height:3em;overflow-wrap:anywhere}
</style><main><h1>Bin Fahad – Duck Studio</h1><p id="status" role="status">Connecting…</p>
<div><button data-action="join">Join</button><button data-action="leave">Leave</button>
<button data-action="pause">Pause / resume</button><button data-action="skip">Skip</button></div>
<form><input type="url" name="link" aria-label="Song link" placeholder="YouTube or SoundCloud link" required>
<button>Play</button></form><p id="message" role="status"></p></main><script src="/duck.js"></script></html>`;

const remoteScript = `
const linkKey = location.hash.slice(1);
if (linkKey) {
  sessionStorage.setItem('duck-invite', linkKey);
  history.replaceState(null, '', location.pathname);
}
const inviteKey = sessionStorage.getItem('duck-invite');
async function request(action, link) {
  const headers = {};
  if (inviteKey) headers['X-Duck-Invite'] = inviteKey;
  if (action) {
    headers['Content-Type'] = 'application/json';
    headers['X-Duck-Control'] = '1';
  }
  const response = await fetch('/player', { headers, method: action ? 'POST' : 'GET',
    body: action ? JSON.stringify({action, link}) : undefined });
  const data = await response.json();
  if (!response.ok) throw new Error(data.error);
  return data;
}
const status = document.querySelector('#status');
const message = document.querySelector('#message');
async function refresh() {
  try {
    const state = await request();
    status.textContent = (state.joined ? 'In ' : 'Ready to join ') + state.room +
      (state.track ? ' · ' + state.track : '');
  } catch (error) { status.textContent = error.message; }
}
async function action(name, link) {
  const buttons = [...document.querySelectorAll('button')];
  buttons.forEach(button => button.disabled = true);
  try { await request(name, link); message.textContent = ''; }
  catch (error) { message.textContent = error.message; }
  finally { buttons.forEach(button => button.disabled = false); await refresh(); }
}
document.querySelectorAll('[data-action]').forEach(button => {
  button.onclick = () => action(button.dataset.action);
});
document.querySelector('form').onsubmit = event => {
  event.preventDefault();
  action('play', new FormData(event.target).get('link'));
};
void refresh();
setInterval(refresh, 2000);
`;

function startRemotePlayer(guild) {
  const settingsPath = join(process.cwd(), 'remote-control.json');
  if (!existsSync(settingsPath)) return;
  let roomId, allowed, inviteHash;
  try {
    const settings = JSON.parse(readFileSync(settingsPath, 'utf8').replace(/^\uFEFF/, ''));
    roomId = settings.voiceChannelId;
    allowed = new Set((settings.allowedLogins ?? []).map(login => login.trim().toLowerCase()).filter(Boolean));
    if (typeof settings.inviteSha256 === 'string' && /^[a-f0-9]{64}$/i.test(settings.inviteSha256))
      inviteHash = Buffer.from(settings.inviteSha256, 'hex');
    if (!/^\d{17,20}$/.test(roomId) || (!allowed.size && !inviteHash)) throw new Error('Missing room or users.');
  } catch {
    console.error('Duck Studio remote settings are invalid.');
    return;
  }
  const json = (res, code, value) => {
    res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify(value));
  };
  const server = createServer(async (req, res) => {
    res.setHeader('Cache-Control', 'no-store');
    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('Content-Security-Policy', "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'");
    const login = req.headers['tailscale-user-login'];
    if (typeof login !== 'string' || !login)
      return json(res, 403, { error: 'This Duck Studio link is private.' });
    const room = guild.channels.cache.get(roomId);
    if (req.method === 'GET' && req.url === '/') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(remotePage);
    }
    if (req.method === 'GET' && req.url === '/duck.js') {
      res.writeHead(200, { 'Content-Type': 'text/javascript; charset=utf-8' });
      return res.end(remoteScript);
    }
    if (req.url !== '/player') return json(res, 404, { error: 'Page not found.' });
    const invite = req.headers['x-duck-invite'];
    const validInvite = inviteHash && typeof invite === 'string' && /^[a-f0-9]{64}$/i.test(invite) &&
      timingSafeEqual(inviteHash, createHash('sha256').update(invite).digest());
    if (!allowed.has(login.toLowerCase()) && !validInvite)
      return json(res, 403, { error: 'The Duck Studio invitation is missing or invalid.' });
    if (!canJoin(room)) return json(res, 503, { error: 'The bot cannot access the configured voice room.' });
    const state = session?.channelId === roomId ? session : undefined;
    if (req.method === 'GET')
      return json(res, 200, { room: room.name, joined: Boolean(state?.ready), track: state?.current?.name });
    if (req.method !== 'POST' || req.headers['x-duck-control'] !== '1' ||
        req.headers['content-type'] !== 'application/json')
      return json(res, 405, { error: 'Invalid player request.' });
    try {
      const chunks = [];
      let size = 0;
      for await (const chunk of req) {
        size += chunk.length;
        if (size > 2048) return json(res, 413, { error: 'Request too large.' });
        chunks.push(chunk);
      }
      const { action, link } = JSON.parse(Buffer.concat(chunks).toString('utf8'));
      // Reload after reading the request body because desktop and Discord controls share the player.
      if (session && session.channelId !== roomId)
        return json(res, 409, { error: 'The bot is busy in another voice room.' });
      if (action === 'join') {
        const active = session ?? connect(guild, room);
        await entersState(active.connection, VoiceConnectionStatus.Ready, 10_000);
      } else if (action === 'leave') {
        if (session) close(session);
      } else if (!session?.ready) {
        return json(res, 409, { error: 'Press Join first.' });
      } else if (action === 'play') {
        const track = typeof link === 'string' && musicLink(link);
        if (!track) return json(res, 400, { error: 'Enter a public YouTube or SoundCloud link.' });
        if (session.queue.length >= 20) return json(res, 409, { error: 'The queue is full.' });
        session.queue.push(track);
        next(session);
      } else if (action === 'skip') {
        if (!skipTrack(session)) return json(res, 409, { error: 'There is no next song.' });
      } else if (action === 'pause') {
        if (session.player.state.status === AudioPlayerStatus.Paused) session.player.unpause();
        else if (!session.player.pause()) return json(res, 409, { error: 'There is no song to pause.' });
      } else return json(res, 400, { error: 'Unknown player action.' });
      json(res, 200, { ok: true });
    } catch {
      json(res, 400, { error: 'The player could not complete this request.' });
    }
  });
  server.on('error', error => console.error('Duck Studio remote player failed:', error.code ?? error.name));
  server.listen(38765, '127.0.0.1');
  server.unref();
}

function connect(guild, channel) {
  const player = createAudioPlayer({ behaviors: { maxMissedFrames: 250 } });
  const connection = joinVoiceChannel({
    guildId: guild.id, channelId: channel.id, adapterCreator: guild.voiceAdapterCreator, selfDeaf: true,
  });
  const state = { channelId: channel.id, player, connection, queue: [], ready: false, volume: desktopVolume, loop: 'off' };
  session = state;
  connection.subscribe(player);
  player.on(AudioPlayerStatus.Idle, old => {
    const track = old.resource?.metadata;
    if (track?.completion) void track.completion.then(() => advance(state, track, true), () => {});
  });
  player.on(AudioPlayerStatus.Playing, (_old, current) => {
    const track = current.resource.metadata;
    if (state.current === track && !track.firstAudioReported) {
      track.firstAudioReported = true;
      if (control) {
        const elapsedMs = Math.round(performance.now() - track.startedAt);
        const firstBytesMs = track.audioEntry?.firstBytesAt == null ? null :
          Math.max(0, Math.round(track.audioEntry.firstBytesAt - track.startedAt));
        void writeFile(control + '.timing', JSON.stringify({
          elapsedMs, firstBytesMs, source: track.audioSource,
        })).catch(() => {});
      }
    }
    if (state.current === track && track.pauseOnStart) {
      track.pauseOnStart = false;
      player.pause();
    }
  });
  player.on('error', error => fail(state, error.resource.metadata, error));
  connection.on('error', error => console.error('Voice connection error:', error.code ?? error.name));
  connection.on('stateChange', (previous, current) => {
    if (session !== state || previous.status === current.status) return;
    if (current.status === VoiceConnectionStatus.Ready) {
      clearTimeout(state.reconnectTimer);
      state.reconnectTimer = undefined;
      state.channelId = connection.joinConfig.channelId;
      state.ready = true;
      next(state);
      return;
    }
    state.ready = false;
    if (current.status === VoiceConnectionStatus.Destroyed) return;
    if (state.reconnectTimer) return;
    state.reconnectTimer = setTimeout(() => {
      const track = state.current ?? state.queue[0];
      if (track) void notice(track, 'انقطع اتصال البوت بالروم الصوتي.');
      close(state);
    }, 20_000);
  });
  connection.on(VoiceConnectionStatus.Destroyed, () => close(state));
  void entersState(connection, VoiceConnectionStatus.Ready, 20_000).then(() => {
    state.ready = true;
    next(state);
  }).catch(() => {
    if (state.queue[0]) void notice(state.queue[0], 'ما قدرت أتصل بالروم الصوتي.');
    close(state);
  });
  return state;
}

client.on('voiceStateUpdate', (previous, current) => {
  if (current.guild.id !== guildId || current.id !== client.user?.id || !session) return;
  if (previous.channelId && !current.channelId) close(session);
  else if (current.channelId) session.channelId = current.channelId;
});

function reply(interaction, content) {
  return interaction.reply({ content, flags: MessageFlags.Ephemeral, allowedMentions: { parse: [] } });
}

async function handle(interaction) {
  if (interaction.guildId !== guildId || !interaction.inCachedGuild()) return;
  const playerButton = interaction.isButton() && ['duck-pause', 'duck-loop', 'duck-skip'].includes(interaction.customId);
  if (!playerButton && !interaction.isChatInputCommand()) return;
  const channel = interaction.guild.voiceStates.cache.get(interaction.user.id)?.channel;
  if (channel?.type !== ChannelType.GuildVoice) return reply(interaction, 'ادخل روم صوتي أول.');
  if (session && session.channelId !== channel.id) return reply(interaction, 'ادخل نفس الروم اللي فيه البوت.');

  if (playerButton) {
    if (!session?.current || interaction.message.id !== playerMessages.get(interaction.channelId)?.message.id)
      return reply(interaction, 'هذا المشغّل ما عاد نشط.');
    if (interaction.customId === 'duck-skip' && !skipTrack(session))
      return reply(interaction, 'ما فيه أغنية بعدها. الحالية بتكمّل.');
    if (interaction.customId === 'duck-loop') session.loop = session.loop === 'track' ? 'off' : 'track';
    if (interaction.customId === 'duck-pause') {
      if (session.player.state.status === AudioPlayerStatus.Paused || session.current.pauseOnStart) {
        session.current.pauseOnStart = false;
        session.player.unpause();
      } else if (!session.player.pause()) session.current.pauseOnStart = true;
    }
    return interaction.deferUpdate();
  }

  if (interaction.commandName === 'nowplaying') {
    if (!session?.current) return reply(interaction, 'ما فيه أغنية شغالة.');
    const room = playerChannels(interaction.guild, channel.id).find(room =>
        playerMessages.has(room.id) && room.permissionsFor(interaction.member)?.has(PermissionFlagsBits.ViewChannel));
    const message = (playerMessages.get(interaction.channelId) ?? playerMessages.get(room?.id))?.message;
    const link = message ? '\n[افتح المشغّل](' + message.url + ')' : '';
    return reply(interaction, playerCard(session).content + link);
  }

  if (interaction.commandName === 'join') {
    if (!channel.permissionsFor(client.user)?.has([
      PermissionFlagsBits.ViewChannel, PermissionFlagsBits.Connect, PermissionFlagsBits.Speak,
    ])) return reply(interaction, 'البوت يحتاج صلاحيات مشاهدة الروم والاتصال والتحدث.');
    await interaction.deferReply({ flags: MessageFlags.Ephemeral });
    if (session && session.channelId !== channel.id) {
      return interaction.editReply('ادخل نفس الروم اللي فيه البوت.');
    }
    const state = session ?? connect(interaction.guild, channel);
    try {
      await entersState(state.connection, VoiceConnectionStatus.Ready, 20_000);
      return interaction.editReply('البوت في الروم وجاهز.');
    } catch {
      return interaction.editReply('ما قدرت أتصل بالروم الصوتي.');
    }
  }

  if (interaction.commandName === 'play') {
    const file = interaction.options.getAttachment('file');
    const link = interaction.options.getString('link')?.trim();
    if (Boolean(file) === Boolean(link)) return reply(interaction, 'حط رابط أو ارفع ملف واحد.');
    let track;
    if (file) {
      const url = new URL(file.url);
      if (url.origin !== 'https://cdn.discordapp.com' || !url.pathname.startsWith('/attachments/') ||
          file.size > maxSize || !/\.(mp3|wav|ogg|opus|flac|m4a|aac|webm)$/i.test(file.name)) {
        return reply(interaction, 'ارفع ملفاً صوتياً مدعوماً بحجم 25 ميغابايت أو أقل.');
      }
      track = { name: file.name.replace(/[\r\n]/g, ' ').slice(0, 100), url: url.href };
    } else {
      track = musicLink(link);
      if (!track) return reply(interaction, 'حط رابط HTTPS مباشر لمقطع من يوتيوب أو ساوند كلاود.');
    }
    if (!channel.permissionsFor(client.user)?.has([
      PermissionFlagsBits.ViewChannel, PermissionFlagsBits.Connect, PermissionFlagsBits.Speak,
    ])) return reply(interaction, 'البوت يحتاج صلاحيات مشاهدة الروم والاتصال والتحدث.');
    const state = session ?? connect(interaction.guild, channel);
    if (state.queue.length >= 20) return reply(interaction, 'الطابور ممتلئ.');
    state.queue.push({ ...track, interaction });
    next(state);
    return reply(interaction, 'تمت إضافة ' + track.name);
  }

  if (!session) return reply(interaction, 'ما فيه تشغيل حالياً.');
  if (interaction.commandName === 'queue') {
    const current = session.current ? 'الحالي — ' + session.current.name : 'ما فيه أغنية شغالة.';
    const pending = session.queue.slice(0, 10).map((track, index) => (index + 1) + '. ' + track.name);
    if (session.queue.length > pending.length) pending.push('+' + (session.queue.length - pending.length));
    return reply(interaction, [current, ...pending].join('\n'));
  }
  if (interaction.commandName === 'stop') {
    close(session);
    return reply(interaction, 'وقف التشغيل وانمسح الطابور.');
  }
  if (interaction.commandName === 'skip') {
    if (!session.current) return reply(interaction, 'ما فيه أغنية شغالة.');
    if (!skipTrack(session)) return reply(interaction, 'ما فيه أغنية بعدها. الحالية بتكمّل.');
    return reply(interaction, 'تم الانتقال للأغنية التالية.');
  }
  if (interaction.commandName === 'volume') {
    const level = interaction.options.getInteger('level', true);
    setVolume(session, level);
    return reply(interaction, 'مستوى الصوت الآن ' + level + '٪.');
  }
  if (interaction.commandName === 'loop') {
    session.loop = interaction.options.getString('mode', true);
    const labels = { track: 'تكرار الأغنية الحالية', queue: 'تكرار الطابور', off: 'إيقاف التكرار' };
    return reply(interaction, 'الوضع الحالي: ' + labels[session.loop] + '.');
  }
  if (!session.current) return reply(interaction, 'ما فيه أغنية شغالة.');
  if (interaction.commandName === 'pause') {
    if (session.player.state.status !== AudioPlayerStatus.Paused && !session.player.pause()) {
      session.current.pauseOnStart = true;
    }
    return reply(interaction, 'تم الإيقاف المؤقت.');
  }
  if (interaction.commandName === 'resume') {
    session.current.pauseOnStart = false;
    session.player.unpause();
    return reply(interaction, 'تم استئناف التشغيل.');
  }
  if (interaction.commandName === 'replay') {
    restartTrack(session, 0);
    return reply(interaction, 'تمت إعادة الأغنية من البداية.');
  }
  if (interaction.commandName === 'forward' || interaction.commandName === 'rewind') {
    const seconds = interaction.options.getInteger('seconds') ?? 10;
    const direction = interaction.commandName === 'forward' ? 1 : -1;
    const offset = Math.max(0, Math.min(1799, position(session) + direction * seconds));
    restartTrack(session, offset);
    return reply(interaction, 'تم الانتقال إلى الثانية ' + Math.floor(offset) + '.');
  }
}

client.on('interactionCreate', interaction => {
  void handle(interaction).catch(error => {
    console.error('Command failed:', error.code ?? error.name);
    if (interaction.isRepliable() && !interaction.replied && !interaction.deferred) {
      void reply(interaction, 'صار خطأ أثناء تنفيذ الأمر.').catch(() => {});
    }
  });
});

client.once('clientReady', async () => {
  try {
    let ownerId;
    if (control) {
      try {
        const { owner } = await client.application.fetch();
        ownerId = owner?.ownerId ?? owner?.id;
      } catch (error) {
        console.error('Could not look up application owner:', error.code ?? error.name);
      }
    }
    if (!guildId) {
      const servers = client.guilds.cache;
      if (!servers.size) {
        reportStatus('Invite required');
        client.destroy();
        process.exitCode = 1;
        return;
      }
      const matching = servers.filter(guild => normalizeName(guild.name) === 'the gangs');
      const owned = servers.filter(guild => guild.ownerId === ownerId);
      const selected = servers.size === 1 ? servers.first() : owned.size === 1 ? owned.first() :
        !control && matching.size === 1 ? matching.first() : undefined;
      if (!selected) {
        reportStatus('Server selection required');
        console.error('Set DISCORD_GUILD_ID to select a server.');
        client.destroy();
        process.exitCode = 1;
        return;
      }
      guildId = selected.id;
    }
    const guild = client.guilds.cache.get(guildId) ?? await client.guilds.fetch(guildId);
    startRemotePlayer(guild);
    startDiscordPlayer(guild);
    if (control) {
      startDesktopControls(guild, ownerId ?? guild.ownerId);
      reportStatus('Ready');
    }
    try {
      const existingCommands = await guild.commands.fetch();
      for (const command of commands) {
        const definition = command.toJSON();
        const existing = existingCommands.find(entry => entry.name === definition.name && entry.type === 1);
        if (!existing?.equals(definition, true)) await guild.commands.create(definition);
      }
    } catch (error) {
      if (!control) throw error;
      console.error('Command sync failed:', error.code ?? error.name);
    }
    console.log('Ready as ' + client.user.tag + ' in ' + guild.name);
    if (!control) reportStatus('Ready');
  } catch (error) {
    console.error('Command registration failed:', error.code ?? error.message);
    reportStatus('Command registration failed: ' + (error.code ?? error.name));
    client.destroy();
    process.exitCode = 1;
  }
});
try {
  await client.login(token);
} catch (error) {
  console.error('Discord login failed:', error.code ?? error.name);
  reportStatus('Discord login failed: ' + (error.code ?? error.name));
  process.exitCode = 1;
}
