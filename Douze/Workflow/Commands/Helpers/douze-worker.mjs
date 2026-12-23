// douze-worker.mjs: helper for Douze worker steps (protocol 2). Print it with `douze worker-helper > douze-worker.mjs`.
//
//   import { serve } from './douze-worker.mjs';
//   serve(async (file, ctx) => ({ content: transform(file.content) }), { concurrency: 4, name: 'my-worker' });
//
// The handler receives the file { path, contentType, metadata, content } (content is a string for text, a Buffer
// otherwise, undefined with `content: false`) and ctx:
//   - step, site, source, and options (the step's `with`),
//   - log(message, level = 'info'): shows a message,
//   - warn(message, { file, line, column } = {}): shows a warning, and shows it again when the result comes from the cache,
//   - error(message, { file, line, column } = {}): fails the file once the handler returns; can be called several times.
// It returns:
//   - null or undefined: the file is dropped,
//   - a string or a Buffer: the new content,
//   - an object { content?, path?, contentType?, metadata? }: what is omitted keeps the input's value, and metadata is
//     merged over the input's,
//   - an array of those: several files.
// A thrown error fails this file only; its `file`, `line` and `column` properties give Douze a position.
//
// With `group-by` (`group-by: all` for every file at once), use serveGroups: its handler receives { key, files } and
// returns an array of files. A file with the path of one of the group is that file, changed; any other one is new.
import { createInterface } from 'node:readline';
import { format } from 'node:util';

export function serve(handler, options = {}) {
  run('file', (request, ctx) => handler(request.files[0], ctx), options);
}

export function serveGroups(handler, options = {}) {
  run('group', (request, ctx) => handler({ key: request.key, files: request.files }, ctx), options);
}

function run(kind, handler, { concurrency = 1, name = 'worker' }) {
  const out = (msg) => process.stdout.write(JSON.stringify(msg) + '\n');
  const log = (message, level = 'info') => out({ type: 'log', level, message: String(message) });
  const pending = new Set();
  const groups = new Map();
  let shared = {};

  // stdout is the protocol's: what a library prints is a message.
  console.log = console.info = (...args) => log(format(...args));
  console.debug = (...args) => log(format(...args), 'debug');

  const start = (request) => {
    const task = handle(request).finally(() => pending.delete(task));
    pending.add(task);
  };

  const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });

  rl.on('line', (line) => {
    let msg;
    try { msg = JSON.parse(line); } catch { return; }

    switch (msg.type) {
      case 'hello':
        shared = { step: msg.step, options: msg.options ?? {}, site: msg.site, source: msg.source, log };
        out({ type: 'ready', protocol: 2, concurrency, name });
        break;

      case 'group':
        // Its files follow, a message each.
        if (msg.count === 0) start({ id: msg.id, key: msg.key, files: [] });
        else groups.set(msg.id, { id: msg.id, key: msg.key, count: msg.count, files: [] });
        break;

      case 'file': {
        const group = groups.get(msg.id);

        if (!group) {
          start({ id: msg.id, files: [decode(msg)] });
        } else if (group.files.push(decode(msg)) === group.count) {
          groups.delete(msg.id);
          start(group);
        }

        break;
      }

      case 'shutdown':
        rl.close();
        break;
    }
  });

  // After 'shutdown', or when Douze closes stdin: answer what is in flight, flush stdout, and exit.
  rl.on('close', async () => {
    await Promise.allSettled([...pending]);
    process.stdout.write('', () => process.exit(0));
  });

  async function handle(request) {
    const { id, files } = request;
    const file = kind === 'file' ? files[0].path : undefined;
    const errors = [];
    const ctx = {
      ...shared,
      warn: (message, at = {}) => out({ type: 'log', id, level: 'warn', message: String(message), file: at.file ?? file, line: at.line, column: at.column }),
      error: (message, at = {}) => { errors.push({ message: String(message), file: at.file ?? file, line: at.line, column: at.column }); },
    };

    try {
      if (kind !== (request.key === undefined ? 'file' : 'group')) {
        throw new Error(kind === 'file' ? "the step has 'group-by': use serveGroups" : "the step has no 'group-by': use serve");
      }

      const contents = new Map(files.map((x) => [x.path, x.content]));
      const result = await handler(request, ctx);

      if (errors.length > 0) {
        out({ type: 'error', id, errors });
        return;
      }

      const results = (result == null ? [] : Array.isArray(result) ? result : [result]).map((x) => encode(x, contents, file));

      // A message per file, so that no line holds a whole site.
      if (results.length > 1) results.forEach((x) => out({ type: 'output', id, files: [x] }));
      out({ type: 'result', id, files: results.length > 1 ? [] : results });
    } catch (e) {
      if (e?.stack) out({ type: 'log', level: 'debug', message: `${file ?? `group '${request.key}'`}: ${e.stack}` });
      errors.push({ message: String(e?.message ?? e), file: e?.file ?? file, line: e?.line, column: e?.column });
      out({ type: 'error', id, errors });
    }
  }
}

function decode(msg) {
  const content = msg.encoding === 'base64' ? Buffer.from(msg.content, 'base64') : msg.content;
  return { path: msg.path, contentType: msg.contentType, metadata: msg.metadata ?? {}, content };
}

function encode(r, contents, defaultPath) {
  if (typeof r === 'string' || r instanceof Uint8Array) r = { content: r };
  const f = { path: r.path, contentType: r.contentType, metadata: r.metadata };
  if (typeof r.content === 'string') {
    // A text that did not change stays in Douze.
    if (r.content !== contents.get(r.path ?? defaultPath)) {
      f.encoding = 'utf8';
      f.content = r.content;
    }
  } else if (r.content instanceof Uint8Array) {
    f.encoding = 'base64';
    f.content = Buffer.from(r.content.buffer, r.content.byteOffset, r.content.byteLength).toString('base64');
  } else if (r.content != null) {
    throw new Error('content must be a string or a Buffer');
  }
  return f;
}
