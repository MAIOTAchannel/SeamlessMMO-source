import { test } from 'node:test';
import assert from 'node:assert/strict';
import { promises as fs } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { validateJob, childPath, processJob, recoverLock, validateQueueLocation } from './worker.mjs';

function job() {
  return { JobId: 'job-1', WorldId: 'world-1', Revision: 2, Target: 'windows',
    WorldJson: JSON.stringify({ SchemaVersion: 1, WorldId: 'world-1', Revision: 2 }) };
}

test('rejects traversal and world revision substitution', () => {
  assert.throws(() => childPath('artifacts', '../outside'));
  assert.throws(() => validateJob({ ...job(), Revision: 3 }));
  assert.throws(() => validateJob({ ...job(), Target: '& calc' }));
  assert.throws(() => validateJob({ ...job(), JobId: '../../outside' }));
});

async function setup(t, value = job()) {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'seamless-admin-build-'));
  t.after(() => fs.rm(directory, { recursive: true, force: true }));
  const request = path.join(directory, 'job-1.request.json');
  await fs.writeFile(request, JSON.stringify(value));
  return { directory, request, options: { queue: directory, project: 'project with spaces', editor: 'Unity.exe' } };
}

test('builds both roles without a shell and verifies fixed world artifact manifests', async t => {
  const { directory, request, options } = await setup(t);
  const calls = [];
  const execute = async (editor, args, log, recordChild) => {
    await recordChild(process.pid);
    assert.equal(JSON.parse(await fs.readFile(path.join(directory, '.worker.lock'))).childPid, process.pid);
    calls.push(args);
    assert.equal(editor, 'Unity.exe');
    const root = args[args.indexOf('-adminBuildOutput') + 1];
    const phase = args[args.indexOf('-adminBuildPhase') + 1];
    const filename = `${phase}.exe`;
    await fs.writeFile(path.join(root, filename), 'artifact');
    await fs.writeFile(path.join(root, `${phase}-manifest.json`), JSON.stringify({
      WorldId: 'world-1', Revision: 2, WorldSha256: createHash('sha256').update(job().WorldJson).digest('hex'),
      Executables: [filename],
    }));
    await recordChild(0);
  };
  assert.equal(await processJob(request, options, execute), true);
  assert.equal(calls.length, 2);
  assert.equal(calls[0][calls[0].indexOf('-standaloneBuildSubtarget') + 1], 'Player');
  assert.equal(calls[1][calls[1].indexOf('-standaloneBuildSubtarget') + 1], 'Server');
  const status = JSON.parse(await fs.readFile(path.join(directory, 'job-1.status.json')));
  assert.equal(status.State, 'Succeeded');
  assert.equal(await processJob(request, options, execute), false);
  assert.equal(calls.length, 2);
});

test('failure remains terminal and prevents server launch after client failure', async t => {
  const { directory, request, options } = await setup(t);
  let calls = 0;
  assert.equal(await processJob(request, options, async () => { calls++; throw new Error('Failed compiler.'); }), false);
  assert.equal(calls, 1);
  assert.equal(JSON.parse(await fs.readFile(path.join(directory, 'job-1.status.json'))).State, 'Failed');
  assert.equal(await processJob(request, options, async () => { calls++; }), false);
  assert.equal(calls, 1);
});

test('successful process exit without artifacts is not successful build', async t => {
  const { directory, request, options } = await setup(t);
  assert.equal(await processJob(request, options, async () => {}), false);
  assert.equal(JSON.parse(await fs.readFile(path.join(directory, 'job-1.status.json'))).State, 'Failed');
});

test('worker lock excludes concurrent builds', async t => {
  const { directory, request, options } = await setup(t);
  await fs.writeFile(path.join(directory, '.worker.lock'), 'another worker');
  assert.equal(await processJob(request, options, async () => assert.fail('must not run')), false);
  assert.equal(await fs.readFile(path.join(directory, '.worker.lock'), 'utf8'), 'another worker');
});

test('interrupted running job is failed instead of automatically rebuilding', async t => {
  const { directory, request, options } = await setup(t);
  await fs.writeFile(path.join(directory, 'job-1.status.json'), JSON.stringify({ State: 'Running' }));
  assert.equal(await processJob(request, options, async () => assert.fail('must not run')), false);
  assert.equal(JSON.parse(await fs.readFile(path.join(directory, 'job-1.status.json'))).State, 'Failed');
});

test('recover refuses locks owned by a live worker or Unity child', async t => {
  const { directory } = await setup(t);
  const lock = path.join(directory, '.worker.lock');
  await fs.writeFile(lock, JSON.stringify({ pid: process.pid, childPid: 0 }));
  await assert.rejects(recoverLock(directory), /still running/);
  await fs.writeFile(lock, JSON.stringify({ pid: 0, childPid: process.pid }));
  await assert.rejects(recoverLock(directory), /still running/);
  await fs.writeFile(lock, JSON.stringify({ pid: 0, childPid: 0 }));
  await recoverLock(directory);
  await assert.rejects(fs.access(lock));
});

test('queue and Editor output boundary agree', () => {
  assert.doesNotThrow(() => validateQueueLocation(path.resolve('repo/outputs/admin-build'), path.resolve('repo/unity')));
  assert.throws(() => validateQueueLocation(path.resolve('other/queue'), path.resolve('repo/unity')));
});

test('unresponsive Unity stops the worker and retains its ownership lock', async t => {
  const { directory, request, options } = await setup(t);
  await assert.rejects(processJob(request, options, async (editor, args, log, recordChild) => {
    await recordChild(process.pid);
    throw new Error('Unity timeout.');
  }), /worker stopped/);
  assert.equal(JSON.parse(await fs.readFile(path.join(directory, '.worker.lock'))).childPid, process.pid);
});
