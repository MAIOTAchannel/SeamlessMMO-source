'use strict';

const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');

const { createAccessVerifier, loadAccessConfig } = require('./access');
const { HttpInputError, readJsonBody } = require('./http-security');
const { createOperationLogger } = require('./operation-log');
const { createK3sClient } = require('./k3s');
const { createWorkloadsService } = require('./workloads');
const { createZonesService } = require('./zones');
const { AuthManagementError, SqlManagementError, createDataExecService } = require('./data-exec');
const { buildPageContentSecurityPolicy, loadGrafanaConfig } = require('./grafana');

const DEFAULT_PORT = 8081;
const DEFAULT_SSE_KEEPALIVE_MS = 20_000;
const PUBLIC_INDEX_PATH = path.join(__dirname, 'public', 'index.html');

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
  });
  res.end(body);
}

function mapErrorStatus(err) {
  if (err instanceof HttpInputError || err instanceof SqlManagementError || err instanceof AuthManagementError) {
    return err.statusCode;
  }
  if (err && Number.isInteger(err.statusCode)) {
    return err.statusCode;
  }
  return 500;
}

function createControlPanelServer(deps) {
  const verifier = deps.verifier;
  const k3s = deps.k3s;
  const workloads = deps.workloads;
  const zones = deps.zones;
  const dataExec = deps.dataExec;
  const emitOperationLog = deps.emitOperationLog || createOperationLogger();
  const grafana = deps.grafana || { enabled: false, origin: null };
  const pageContentSecurityPolicy = buildPageContentSecurityPolicy(grafana);
  const sseKeepaliveMs = deps.sseKeepaliveMs ?? DEFAULT_SSE_KEEPALIVE_MS;
  const indexHtmlProvider = deps.indexHtmlProvider || (() => fs.readFileSync(PUBLIC_INDEX_PATH, 'utf8'));

  const sseClients = new Set();

  function broadcastState() {
    if (sseClients.size === 0) return;
    const payload = `event: state\ndata: ${JSON.stringify({ k3s: k3s.getState(), zones: zones.getSnapshot() })}\n\n`;
    for (const client of sseClients) {
      try {
        client.write(payload);
      } catch {
        sseClients.delete(client);
      }
    }
  }

  function startSseKeepalive(res) {
    const timer = setInterval(() => {
      try {
        res.write(': keepalive\n\n');
      } catch {
        clearInterval(timer);
      }
    }, sseKeepaliveMs);
    timer.unref?.();
    return timer;
  }

  const server = http.createServer(async (req, res) => {
    const method = String(req.method || 'GET').toUpperCase();
    const parsedUrl = new URL(req.url || '/', 'http://localhost');
    const pathname = parsedUrl.pathname;

    let auth;
    try {
      auth = await verifier.authorizeRequest(req);
    } catch {
      sendJson(res, 500, { ok: false, error: 'Authorization error.' });
      return;
    }

    if (!auth.ok) {
      sendJson(res, auth.statusCode || 401, { ok: false, code: auth.code, error: auth.error });
      return;
    }

    if (auth.isHealthCheck) {
      sendJson(res, 200, { ok: true });
      return;
    }

    const actor = auth.email;

    try {
      if (method === 'GET' && pathname === '/') {
        const html = indexHtmlProvider();
        res.writeHead(200, {
          'Content-Type': 'text/html; charset=utf-8',
          'Cache-Control': 'no-store',
          'X-Content-Type-Options': 'nosniff',
          // 別サイトからの遷移でも開けるので、ほかのページに埋め込まれないようにする。
          // iframe に読み込める相手は Grafana のオリジンだけ（未設定なら何も読み込めない）。
          'Content-Security-Policy': pageContentSecurityPolicy,
          'X-Frame-Options': 'DENY',
        });
        res.end(html);
        return;
      }

      if (method === 'GET' && pathname === '/api/grafana') {
        sendJson(res, 200, { ok: true, enabled: grafana.enabled, origin: grafana.origin });
        return;
      }

      if (method === 'GET' && pathname === '/api/state') {
        sendJson(res, 200, { ok: true, k3s: k3s.getState(), zones: zones.getSnapshot() });
        return;
      }

      if (method === 'POST' && pathname === '/api/refresh') {
        await Promise.all([k3s.pollOnce(), zones.refreshAll()]);
        broadcastState();
        sendJson(res, 200, { ok: true, k3s: k3s.getState(), zones: zones.getSnapshot() });
        return;
      }

      if (method === 'GET' && pathname === '/api/events') {
        res.writeHead(200, {
          'Content-Type': 'text/event-stream; charset=utf-8',
          'Cache-Control': 'no-store',
          Connection: 'keep-alive',
          'X-Accel-Buffering': 'no',
        });
        res.write(`event: state\ndata: ${JSON.stringify({ k3s: k3s.getState(), zones: zones.getSnapshot() })}\n\n`);
        sseClients.add(res);
        const keepalive = startSseKeepalive(res);
        req.on('close', () => {
          clearInterval(keepalive);
          sseClients.delete(res);
        });
        return;
      }

      if (method === 'GET' && pathname === '/api/logs/stream') {
        const source = parsedUrl.searchParams.get('source') || '';
        const target = parsedUrl.searchParams.get('target') || '';
        const tail = Number(parsedUrl.searchParams.get('tail') || 100);

        res.writeHead(200, {
          'Content-Type': 'text/event-stream; charset=utf-8',
          'Cache-Control': 'no-store',
          Connection: 'keep-alive',
          'X-Accel-Buffering': 'no',
        });

        const sendLine = (event, data) => {
          try {
            res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
          } catch {
            // ignore closed stream
          }
        };

        let proc;
        try {
          if (source === 'k3s') {
            proc = k3s.streamPodLogs(target, {
              tailLines: tail,
              onData: (text) => sendLine('log', { stream: 'stdout', text }),
              onError: (text) => sendLine('log', { stream: 'stderr', text }),
              onClose: (code) => {
                sendLine('end', { code });
                res.end();
              },
            });
          } else if (source === 'i3') {
            proc = zones.streamZoneLogs(target, {
              onData: (text) => sendLine('log', { stream: 'stdout', text }),
              onError: (text) => sendLine('log', { stream: 'stderr', text }),
              onClose: (code) => {
                sendLine('end', { code });
                res.end();
              },
            });
          } else {
            sendLine('error', { error: 'source must be k3s or i3.' });
            res.end();
            return;
          }
        } catch (err) {
          sendLine('error', { error: err.message });
          res.end();
          return;
        }

        const keepalive = startSseKeepalive(res);
        req.on('close', () => {
          clearInterval(keepalive);
          proc?.kill();
        });
        return;
      }

      if (method === 'POST' && pathname === '/api/workloads/scale') {
        const body = await readJsonBody(req);
        try {
          const result = await workloads.scale(body);
          emitOperationLog({ actor, action: 'workload.scale', target: `${result.kind}/${result.name}`, result: 'ok' });
          await k3s.pollOnce();
          broadcastState();
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'workload.scale', target: String(body?.name || ''), result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/workloads/restart') {
        const body = await readJsonBody(req);
        try {
          const result = await workloads.restart(body);
          emitOperationLog({ actor, action: 'workload.restart', target: `${result.kind}/${result.name}`, result: 'ok' });
          await k3s.pollOnce();
          broadcastState();
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'workload.restart', target: String(body?.name || ''), result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/zones/drain') {
        const body = await readJsonBody(req);
        const zoneId = String(body?.zoneId || '');
        const drain = body?.drain !== false;
        try {
          const result = await zones.setDrain(zoneId, drain);
          emitOperationLog({
            actor,
            action: drain ? 'zone.drain' : 'zone.undrain',
            target: `${result.zoneName}:${result.zoneId}`,
            result: 'ok',
          });
          broadcastState();
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({
            actor,
            action: drain ? 'zone.drain' : 'zone.undrain',
            target: zoneId,
            result: 'error',
            statusCode: mapErrorStatus(err),
          });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/zones/control') {
        const body = await readJsonBody(req);
        const zone = String(body?.zone || '');
        const action = String(body?.action || '');
        try {
          const result = await zones.controlZone(body);
          emitOperationLog({ actor, action: `zone.${action}`, target: zone, result: 'ok' });
          broadcastState();
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: `zone.${action}`, target: zone, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'GET' && pathname === '/api/data/sql/schema') {
        const table = parsedUrl.searchParams.get('table') || undefined;
        sendJson(res, 200, await dataExec.sqlSchema({ table }));
        return;
      }

      if (method === 'POST' && pathname === '/api/data/sql/query') {
        const body = await readJsonBody(req);
        sendJson(res, 200, await dataExec.sqlQuery(body));
        return;
      }

      if (method === 'POST' && pathname === '/api/data/sql/row') {
        const body = await readJsonBody(req);
        const action = String(body?.action || '');
        const target = String(body?.table || '');
        try {
          const result = await dataExec.sqlMutation(body);
          emitOperationLog({ actor, action: `sql.${action}`, target, result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: `sql.${action}`, target, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/data/sql/raw') {
        const body = await readJsonBody(req);
        try {
          const result = await dataExec.sqlRaw(body);
          emitOperationLog({ actor, action: 'sql.raw', target: 'progress', result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'sql.raw', target: 'progress', result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/data/redis/scan') {
        const body = await readJsonBody(req);
        sendJson(res, 200, await dataExec.redisScan(body));
        return;
      }

      if (method === 'POST' && pathname === '/api/data/redis/get') {
        const body = await readJsonBody(req);
        sendJson(res, 200, await dataExec.redisGet(body));
        return;
      }

      if (method === 'POST' && pathname === '/api/data/redis/set') {
        const body = await readJsonBody(req);
        const target = String(body?.key || '');
        try {
          const result = await dataExec.redisSet(body);
          emitOperationLog({ actor, action: 'redis.set', target, result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'redis.set', target, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/data/redis/del') {
        const body = await readJsonBody(req);
        const target = String(body?.key || '');
        try {
          const result = await dataExec.redisDel(body);
          emitOperationLog({ actor, action: 'redis.del', target, result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'redis.del', target, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/data/redis/command') {
        const body = await readJsonBody(req);
        const cmdName = Array.isArray(body?.args) && body.args.length > 0 ? String(body.args[0]) : 'redis';
        try {
          const result = await dataExec.redisCommand(body);
          emitOperationLog({ actor, action: 'redis.command', target: cmdName, result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: 'redis.command', target: cmdName, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      if (method === 'POST' && pathname === '/api/data/auth/list') {
        const body = await readJsonBody(req);
        sendJson(res, 200, await dataExec.authList(body));
        return;
      }

      if (method === 'POST' && pathname === '/api/data/auth/mutate') {
        const body = await readJsonBody(req);
        const action = String(body?.action || '');
        const target = String(body?.username || body?.userId || '');
        try {
          const result = await dataExec.authMutation(body);
          emitOperationLog({ actor, action: `auth.${action}`, target, result: 'ok' });
          sendJson(res, 200, result);
        } catch (err) {
          emitOperationLog({ actor, action: `auth.${action}`, target, result: 'error', statusCode: mapErrorStatus(err) });
          throw err;
        }
        return;
      }

      sendJson(res, 404, { ok: false, error: 'Not found.' });
    } catch (err) {
      const status = mapErrorStatus(err);
      const payload = { ok: false, error: err?.message || 'Internal error.' };
      if (err?.details) payload.details = err.details;
      sendJson(res, status, payload);
    }
  });

  return { broadcastState, server };
}

function startFromEnv(env = process.env) {
  const accessConfig = loadAccessConfig(env);
  const verifier = createAccessVerifier(accessConfig);
  const k3s = createK3sClient();
  const workloads = createWorkloadsService({ runKubectl: k3s.runKubectl });
  const zones = createZonesService();
  const dataExec = createDataExecService({ runKubectl: k3s.runKubectl });
  const emitOperationLog = createOperationLogger();
  const grafana = loadGrafanaConfig(env, { publicHost: accessConfig.publicHost });

  const { server, broadcastState } = createControlPanelServer({
    verifier,
    grafana,
    k3s,
    workloads,
    zones,
    dataExec,
    emitOperationLog,
  });

  const port = Number(env.CP_PORT || DEFAULT_PORT);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error('CP_PORT must be a valid TCP port.');
  }

  k3s.startPolling(15_000, broadcastState);
  void zones.refreshAll().then(broadcastState);
  const zoneTimer = setInterval(() => {
    void zones.refreshAll().then(broadcastState);
  }, 15_000);
  zoneTimer.unref?.();

  server.listen(port, () => {
    process.stdout.write(`${JSON.stringify({ type: 'control-panel.started', port })}\n`);
  });

  return { server, k3s, zones, zoneTimer };
}

if (require.main === module) {
  startFromEnv(process.env);
}

module.exports = {
  DEFAULT_PORT,
  DEFAULT_SSE_KEEPALIVE_MS,
  createControlPanelServer,
  startFromEnv,
};
