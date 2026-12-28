'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');

const MANIFEST_DIR = __dirname;

function readManifest(name) {
  return fs.readFileSync(path.join(MANIFEST_DIR, name), 'utf8');
}

function splitYamlDocs(raw) {
  return raw
    .split(/^---\s*$/m)
    .map((doc) => doc.trim())
    .filter((doc) => doc.length > 0 && !doc.split(/\r?\n/).every((l) => !l.trim() || l.trim().startsWith('#')));
}

test('all expected manifest files exist and contain valid YAML document headers', () => {
  const requiredFiles = [
    'namespace.yaml',
    'rbac.yaml',
    'panel.yaml',
    'cloudflared.yaml',
    'networkpolicies.yaml',
    'secrets.example.yaml',
    'Dockerfile',
    'Dockerfile.dockerignore',
  ];
  for (const file of requiredFiles) {
    assert.equal(fs.existsSync(path.join(MANIFEST_DIR, file)), true, `Missing ${file}`);
  }

  for (const yamlFile of requiredFiles.filter((f) => f.endsWith('.yaml'))) {
    const docs = splitYamlDocs(readManifest(yamlFile));
    assert.ok(docs.length >= 1, `${yamlFile} should contain at least one YAML document`);
    for (const doc of docs) {
      assert.match(doc, /^apiVersion:\s+\S+/m, `${yamlFile} doc missing apiVersion`);
      assert.match(doc, /^kind:\s+\S+/m, `${yamlFile} doc missing kind`);
    }
  }
});

test('RBAC Role is scoped to default namespace and forbids Secret read, ConfigMap write, apply, and delete (code enforces no set-image)', () => {
  const rbac = readManifest('rbac.yaml');
  assert.doesNotMatch(rbac, /kind:\s*ClusterRole/);
  assert.doesNotMatch(rbac, /kind:\s*ClusterRoleBinding/);
  assert.match(rbac, /kind:\s*Role\b[\s\S]*namespace:\s*default\b/);

  // Forbidden resources & verbs
  assert.doesNotMatch(rbac, /"secrets"|'secrets'|\bsecrets\b/);
  assert.doesNotMatch(rbac, /"configmaps"|'configmaps'|\bconfigmaps\b/);
  assert.doesNotMatch(rbac, /"delete"|'delete'/);
  assert.doesNotMatch(rbac, /"update"|'update'/);
  assert.doesNotMatch(rbac, /"deletecollection"/);

  // Only pods/exec should have create
  const rulesSection = rbac.split(/rules:/)[1].split(/---/)[0];
  const createMatches = [...rulesSection.matchAll(/verbs:.*create/g)];
  assert.equal(createMatches.length, 1, 'Only one rule (pods/exec) may grant create');
  assert.match(rulesSection, /resources:\s*\["pods\/exec"\]\s*\n\s*verbs:\s*\["create"\]/);

  // Required §4.2 permissions
  assert.match(rulesSection, /"pods",\s*"events"/);
  assert.match(rulesSection, /"pods\/log"/);
  assert.match(rulesSection, /"deployments",\s*"statefulsets"/);
  assert.match(rulesSection, /"deployments\/scale"/);
  assert.match(rulesSection, /apiGroups:\s*\["metrics\.k8s\.io"\]/);
});

test('NetworkPolicies restrict panel ingress to cloudflared and allow panel to zonemanager 7060', () => {
  const np = readManifest('networkpolicies.yaml');
  assert.match(np, /name:\s*panel-allow-cloudflared-only[\s\S]*namespace:\s*seamless-panel[\s\S]*app:\s*cloudflared[\s\S]*port:\s*8081/);
  assert.match(np, /name:\s*zonemanager-allow-panel[\s\S]*namespace:\s*default[\s\S]*seamless-panel[\s\S]*port:\s*7060/);
});

test('panel Pod uses numeric runAsUser/runAsGroup/fsGroup, readable Secret key mode, and writable HOME', () => {
  const panel = readManifest('panel.yaml');
  const dockerfile = readManifest('Dockerfile');
  assert.match(panel, /runAsNonRoot:\s*true/);
  assert.match(panel, /runAsUser:\s*1000\b/);
  assert.match(panel, /runAsGroup:\s*1000\b/);
  assert.match(panel, /fsGroup:\s*1000\b/);
  assert.match(panel, /defaultMode:\s*0440\b/);
  assert.match(panel, /name:\s*HOME\s*\n\s*value:\s*"\/tmp"/);
  assert.match(dockerfile, /^USER\s+1000:1000$/m);
});

test('cloudflared disables serviceAccount token mounting and manifests contain no hardcoded real domains or emails', () => {
  const cf = readManifest('cloudflared.yaml');
  assert.match(cf, /automountServiceAccountToken:\s*false/);
  assert.match(cf, /secretKeyRef:\s*\n\s*name:\s*cloudflared-tunnel\s*\n\s*key:\s*TUNNEL_TOKEN/);

  for (const file of ['panel.yaml', 'cloudflared.yaml', 'secrets.example.yaml', 'rbac.yaml', 'networkpolicies.yaml']) {
    const text = readManifest(file);
    assert.doesNotMatch(text, /maiotanet\.work/i, `${file} must not hardcode public hostname`);
    assert.doesNotMatch(text, /@gmail\.com|@outlook\.com|@icloud\.com/i, `${file} must not contain real emails`);
  }
});
