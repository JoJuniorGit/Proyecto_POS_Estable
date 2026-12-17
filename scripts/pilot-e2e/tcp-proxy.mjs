// Transparent TCP proxy with a local HTTP control surface used by the WPF network-cut
// scenario. All traffic is forwarded to the real backend; `cut=true` drops every
// active connection and refuses new ones until restored. When `--httpLog` is set it also
// records HTTP request start lines and Idempotency-Key headers observed on the wire.
import http from 'node:http';
import net from 'node:net';
import { appendFileSync, mkdirSync } from 'node:fs';
import { dirname } from 'node:path';

const args = Object.fromEntries(
  process.argv.slice(2).map((arg) => {
    const [key, ...rest] = arg.replace(/^--/, '').split('=');
    return [key, rest.join('=') || 'true'];
  })
);

const listenHost = args.host || '127.0.0.1';
const listenPort = Number(args.port || 5100);
const targetHost = args.targetHost || '127.0.0.1';
const targetPort = Number(args.targetPort || 5000);
const controlPort = Number(args.controlPort || 5101);
const logFile = args.log;
const httpLog = args.httpLog;

let cut = false;
const sockets = new Set();

function log(message) {
  const line = `[${new Date().toISOString()}] ${message}`;
  if (logFile) {
    try {
      mkdirSync(dirname(logFile), { recursive: true });
      appendFileSync(logFile, `${line}\n`);
    } catch { /* ignore */ }
  }
  if (args.quiet !== 'true') console.log(line);
}

function logHttp(entry) {
  if (!httpLog) return;
  try {
    mkdirSync(dirname(httpLog), { recursive: true });
    appendFileSync(httpLog, `${JSON.stringify({ at: new Date().toISOString(), ...entry })}\n`);
  } catch { /* ignore */ }
}

function inspectClientChunk(buffer, state) {
  state.pending = (state.pending + buffer.toString('latin1')).slice(-16384);
  // Parse one or more complete HTTP request headers from the pending stream.
  for (;;) {
    const headerEnd = state.pending.indexOf('\r\n\r\n');
    if (headerEnd < 0) return;
    const head = state.pending.slice(0, headerEnd);
    state.pending = state.pending.slice(headerEnd + 4);
    const lines = head.split('\r\n');
    const requestLine = lines.shift() || '';
    const match = /^([A-Z]+)\s+(\S+)\s+HTTP\/1\.[01]$/.exec(requestLine);
    if (!match) continue;
    const headers = {};
    for (const line of lines) {
      const idx = line.indexOf(':');
      if (idx > 0) headers[line.slice(0, idx).trim().toLowerCase()] = line.slice(idx + 1).trim();
    }
    logHttp({
      method: match[1],
      path: match[2],
      idempotencyKey: headers['idempotency-key'] || null,
      hasIdempotencyKey: Boolean(headers['idempotency-key']),
      authorizationPresent: Boolean(headers.authorization),
    });
  }
}

const server = net.createServer((client) => {
  if (cut) {
    client.destroy();
    return;
  }
  const upstream = net.connect(targetPort, targetHost);
  const state = { pending: '' };
  sockets.add(client);
  sockets.add(upstream);
  const cleanup = () => {
    sockets.delete(client);
    sockets.delete(upstream);
    client.destroy();
    upstream.destroy();
  };
  client.on('error', cleanup);
  upstream.on('error', cleanup);
  client.on('close', cleanup);
  upstream.on('close', cleanup);
  client.on('data', (chunk) => {
    if (httpLog) inspectClientChunk(chunk, state);
  });
  client.pipe(upstream);
  upstream.pipe(client);
});

function dropAll() {
  for (const socket of sockets) {
    try { socket.destroy(); } catch { /* ignore */ }
  }
  sockets.clear();
}

const control = http.createServer((req, res) => {
  if (req.url?.startsWith('/cut')) {
    cut = true;
    dropAll();
    log('CUT enabled; dropped active sockets');
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ cut }));
    return;
  }
  if (req.url?.startsWith('/restore')) {
    cut = false;
    log('CUT disabled; proxy restored');
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ cut }));
    return;
  }
  if (req.url?.startsWith('/status')) {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ cut, sockets: sockets.size, target: `${targetHost}:${targetPort}` }));
    return;
  }
  res.writeHead(404, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify({ error: 'not found' }));
});

server.listen(listenPort, listenHost, () => {
  log(`TCP proxy listening http://${listenHost}:${listenPort} -> http://${targetHost}:${targetPort}`);
});
control.listen(controlPort, listenHost, () => {
  log(`Control listening http://${listenHost}:${controlPort} (/cut, /restore, /status)`);
});

process.on('SIGTERM', () => { server.close(); control.close(); process.exit(0); });
process.on('SIGINT', () => { server.close(); control.close(); process.exit(0); });
