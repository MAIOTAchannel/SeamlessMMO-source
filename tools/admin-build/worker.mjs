import { promises as fs, constants } from 'node:fs';
import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const safeId = /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}$/;
const maxJobBytes = 4 * 1024 * 1024;
const maxRequestBytes = maxJobBytes * 6 + 4096;

export function validateJob(job) {
  if (!job || !safeId.test(job.JobId ?? '') || !safeId.test(job.WorldId ?? '') ||
      !Number.isSafeInteger(job.Revision) || job.Revision < 1 ||
      !['windows', 'linux'].includes(job.Target) || typeof job.WorldJson !== 'string')
    throw new Error('Invalid build job identity or target.');
  if (Buffer.byteLength(job.WorldJson, 'utf8') > maxJobBytes)
    throw new Error('World exceeds the build input limit.');
  const world = JSON.parse(job.WorldJson);
  if (world.WorldId !== job.WorldId || world.Revision !== job.Revision || world.SchemaVersion !== 1)
    throw new Error('Saved world identity does not match the build job.');
  return world;
}

export function childPath(root, id) {
  if (!safeId.test(id)) throw new Error('Invalid path identifier.');
  return path.join(path.resolve(root), id);
}

export async function writeJsonAtomic(file, value) {
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    await fs.writeFile(temporary, `${JSON.stringify(value, null, 2)}\n`, { flag: 'wx' });
    await fs.rename(temporary, file);
  } finally { await fs.unlink(temporary).catch(error => { if (error.code !== 'ENOENT') throw error; }); }
}

function isAlive(pid) {
  if (!Number.isSafeInteger(pid) || pid < 1) return false;
  try { process.kill(pid, 0); return true; }
  catch (error) { return error.code !== 'ESRCH'; }
}

export async function recoverLock(queue) {
  const lockFile = path.join(path.resolve(queue), '.worker.lock');
  const text = await fs.readFile(lockFile, 'utf8');
  const owner = JSON.parse(text);
  if (isAlive(owner.pid) || isAlive(owner.childPid)) throw new Error('Worker or its Unity process is still running.');
  if (await fs.readFile(lockFile, 'utf8') !== text) throw new Error('Lock owner changed.');
  await fs.unlink(lockFile);
}

export function validateQueueLocation(queue, project) {
  const outputRoot = path.resolve(project, '..', 'outputs');
  const relative = path.relative(outputRoot, path.resolve(queue));
  if (!relative || relative === '..' || relative.startsWith('..' + path.sep) || path.isAbsolute(relative))
    throw new Error('Queue must be below the Unity repository outputs directory.');
}

async function runUnity(executable, args, logFile, recordChild = async () => {}) {
  await new Promise((resolve, reject) => {
    const child = spawn(executable, [...args, '-logFile', logFile], {
      shell: false, windowsHide: true, stdio: 'ignore',
    });
    // ビルド専用プロセスだけを期限管理し、ユーザーの開いているEditorへは触れない。
    let timedOut = false;
    const recorded = child.pid ? recordChild(child.pid) : Promise.resolve();
    let terminationTimer;
    const timeout = setTimeout(() => {
      timedOut = true;
      child.kill();
      terminationTimer = setTimeout(() => {
        child.kill('SIGKILL');
        child.unref();
        reject(new Error('Unity did not stop after timeout; lock retained until its process exits.'));
      }, 15000);
    }, 3600000);
    child.once('error', error => { clearTimeout(timeout); reject(error); });
    child.once('exit', async code => {
      clearTimeout(timeout);
      clearTimeout(terminationTimer);
      try {
        await recorded;
        await recordChild(0);
        if (timedOut) reject(new Error('Unity build exceeded 60 minutes.'));
        else if (code === 0) resolve();
        else reject(new Error(`Unity build failed (exit ${code}). Inspect the job build log.`));
      } catch (error) { reject(error); }
    });
  });
}

export async function processJob(requestFile, options, execute = runUnity) {
  const { queue, project, editor } = options;
  const requestName = path.basename(requestFile, '.request.json');
  if (!safeId.test(requestName)) return false;
  const queueRoot = path.resolve(queue);
  if (path.resolve(requestFile) !== path.join(queueRoot, `${requestName}.request.json`))
    throw new Error('Request must be a direct child of the queue.');
  const jobRoot = childPath(path.join(queueRoot, 'artifacts'), requestName);
  const statusFile = path.join(queueRoot, `${requestName}.status.json`);
  let job;
  const status = async (State, Message, ArtifactPath = '') => writeJsonAtomic(statusFile, {
    JobId: requestName, State, Message, ArtifactPath,
    WorldId: job?.WorldId ?? '', Revision: job?.Revision ?? 0,
  });
  const lockFile = path.join(queueRoot, '.worker.lock');
  let lock;
  try { lock = await fs.open(lockFile, 'wx'); }
  catch (error) { if (error.code === 'EEXIST') return false; throw error; }
  try {
    const recordChild = async childPid => fs.writeFile(lockFile, JSON.stringify({ pid: process.pid, childPid, job: requestName }));
    await recordChild(0);
    try {
      const previous = JSON.parse(await fs.readFile(statusFile, 'utf8'));
      if (['Succeeded', 'Failed'].includes(previous.State)) return false;
      if (previous.State === 'Running') {
        await status('Failed', 'Previous worker stopped during this build. Submit a new job.');
        return false;
      }
    } catch (error) { if (error.code !== 'ENOENT') throw error; }
    const stat = await fs.lstat(requestFile);
    if (!stat.isFile() || stat.isSymbolicLink() || stat.size > maxRequestBytes)
      throw new Error('Invalid build request file.');
    job = JSON.parse(await fs.readFile(requestFile, 'utf8'));
    validateJob(job);
    if (job.JobId !== requestName) throw new Error('Request filename does not match job identity.');
    const artifactsRoot = path.dirname(jobRoot);
    await fs.mkdir(artifactsRoot, { recursive: true });
    if ((await fs.lstat(artifactsRoot)).isSymbolicLink() ||
        await fs.realpath(artifactsRoot) !== path.join(await fs.realpath(queueRoot), 'artifacts'))
      throw new Error('Artifact directory must not be a link.');
    await fs.mkdir(jobRoot);
    const worldPath = path.join(jobRoot, 'world.json');
    await fs.writeFile(worldPath, job.WorldJson, { flag: 'wx' });
    await status('Running', 'Building client and dedicated servers.');
    const baseArgs = ['-batchmode', '-quit', '-projectPath', path.resolve(project),
      '-executeMethod', 'AdminWorldBuildCli.Build', '-adminWorld', worldPath,
      '-adminBuildOutput', jobRoot];
    await execute(editor, [...baseArgs, '-buildTarget', 'Win64', '-standaloneBuildSubtarget', 'Player',
      '-adminBuildPhase', 'client'], path.join(jobRoot, 'client-build.log'), recordChild);
    await execute(editor, [...baseArgs, '-buildTarget', job.Target === 'linux' ? 'Linux64' : 'Win64',
      '-standaloneBuildSubtarget', 'Server', '-adminBuildPhase', 'server'], path.join(jobRoot, 'server-build.log'), recordChild);
    // 終了コードだけで成功にせず、Editorが生成した成果物と同梱版の証跡を照合する。
    const manifests = [];
    for (const phase of ['client', 'server']) {
      const manifest = JSON.parse(await fs.readFile(path.join(jobRoot, `${phase}-manifest.json`), 'utf8'));
      const hash = createHash('sha256').update(job.WorldJson).digest('hex');
      if (manifest.WorldSha256 !== hash || manifest.WorldId !== job.WorldId || manifest.Revision !== job.Revision ||
          !Array.isArray(manifest.Executables) || manifest.Executables.length === 0)
        throw new Error('Build manifest does not match the requested world.');
      for (const artifact of manifest.Executables) {
        const resolved = path.resolve(jobRoot, artifact);
        if (!resolved.startsWith(jobRoot + path.sep)) throw new Error('Build artifact escaped job directory.');
        await fs.access(resolved, constants.R_OK);
      }
      manifests.push(manifest);
    }
    await writeJsonAtomic(path.join(jobRoot, 'build-manifest.json'), { JobId: job.JobId, Builds: manifests });
    await status('Succeeded', 'Client and dedicated server artifacts are ready.', jobRoot);
    return true;
  } catch (error) {
    // エラーにはプロセス引数・環境変数・ワールド本文を載せない。
    await status('Failed', error.message);
    return false;
  } finally {
    await lock.close();
    const owner = JSON.parse(await fs.readFile(lockFile, 'utf8'));
    if (!isAlive(owner.childPid)) await fs.unlink(lockFile);
    else throw new Error('Unity is still running; worker stopped with its lock retained.');
  }
}

async function main() {
  const options = {};
  for (let i = 2; i < process.argv.length; i++) {
    const name = process.argv[i];
    if (name === '--once') options.once = true;
    else if (name === '--recover-lock') options.recover = true;
    else if (['--queue', '--project', '--editor'].includes(name)) options[name.slice(2)] = process.argv[++i];
    else throw new Error(`Unknown option: ${name}`);
  }
  if (!options.queue || !options.project || !options.editor)
    throw new Error('Usage: node worker.mjs --queue DIR --project UNITY_PROJECT --editor UNITY_EXE [--once]');
  await fs.access(path.join(options.project, 'ProjectSettings', 'ProjectVersion.txt'));
  await fs.access(options.editor);
  validateQueueLocation(options.queue, options.project);
  await fs.mkdir(options.queue, { recursive: true });
  if (options.recover) await recoverLock(options.queue);
  do {
    for (const name of (await fs.readdir(options.queue)).filter(name => name.endsWith('.request.json')).sort())
      await processJob(path.join(path.resolve(options.queue), name), options);
    if (!options.once) await new Promise(resolve => setTimeout(resolve, 2000));
  } while (!options.once);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url))
  main().catch(error => { console.error(error.message); process.exitCode = 1; });
