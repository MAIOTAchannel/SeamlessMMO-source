'use strict';

// 「検索とグラフ」ページの設定（設計書 §4.10）。
// パネルは Grafana への通信を中継しない。ブラウザーが別のホスト名の Grafana を iframe で開くだけなので、
// ここで扱うのは「どのホストの Grafana を開くか」の設定の検証だけである。

function parseGrafanaOrigin(raw, publicHost) {
  let parsed;
  try {
    parsed = new URL(raw);
  } catch {
    throw new Error('CP_GRAFANA_URL must be an absolute URL.');
  }
  if (parsed.protocol !== 'https:') {
    throw new Error('CP_GRAFANA_URL must use https.');
  }
  if (parsed.username || parsed.password || parsed.search || parsed.hash || (parsed.pathname !== '/' && parsed.pathname !== '')) {
    throw new Error('CP_GRAFANA_URL must be an origin without credentials, path, query, or fragment.');
  }
  // 同じホスト名だと、Grafana の画面で動くスクリプトがパネルの API を呼べてしまう（§4.10）。
  if (typeof publicHost === 'string' && parsed.host.toLowerCase() === publicHost.toLowerCase()) {
    throw new Error('CP_GRAFANA_URL must not be the same host as CP_PUBLIC_HOST.');
  }
  return parsed.origin;
}

// CP_GRAFANA_URL が未設定なら無効（ページは「未設定」と表示する）。不正な値なら起動しない。
// iframe は Grafana のダッシュボード一覧（/dashboards）を開き、移動は Grafana 自身のメニューで行う。
// 以前の CP_GRAFANA_DASHBOARDS（並べるダッシュボードの一覧）は使わない。残っていても無視する。
function loadGrafanaConfig(env = process.env, { publicHost } = {}) {
  const rawUrl = String(env.CP_GRAFANA_URL ?? '').trim();
  if (!rawUrl) {
    return { enabled: false, origin: null };
  }
  return { enabled: true, origin: parseGrafanaOrigin(rawUrl, publicHost) };
}

// ページ本体の応答に付ける Content-Security-Policy。
// パネル自身はどこにも埋め込ませず、iframe に読み込める相手は Grafana のオリジンだけにする。
function buildPageContentSecurityPolicy(grafanaConfig) {
  const frameSrc = grafanaConfig?.enabled && grafanaConfig.origin ? grafanaConfig.origin : "'none'";
  return `frame-ancestors 'none'; frame-src ${frameSrc}`;
}

module.exports = {
  buildPageContentSecurityPolicy,
  loadGrafanaConfig,
};
