import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import {
  cp,
  mkdir,
  readdir,
  readFile,
  rm,
  stat,
  writeFile,
} from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  assertReleaseDirectoryClean,
  manifestEntriesIn,
} from './release-artifacts.mjs';
import {
  REQUIRED_SOURCE_ENTRIES,
  SOURCE_DIRECTORIES,
  SOURCE_FILES,
  SOURCE_PACKAGE_NOTE,
  sourceExclusionReason,
  sourcePackageNote,
  sourceSecretFindings,
} from './source-artifact-rules.mjs';
import { createZipArchiveFromDirectory } from './zip-tree.mjs';

const root = resolve(fileURLToPath(new URL('..', import.meta.url)));
const packageJson = JSON.parse(
  await readFile(join(root, 'package.json'), 'utf8'),
);
const releaseOutput = resolve(root, 'release-dist');
const archiveName = `novabay-v${packageJson.version}-source.zip`;
const destination = resolve(releaseOutput, archiveName);
const checksumsPath = resolve(releaseOutput, 'SHA256SUMS.txt');
const staging = resolve(root, 'node_modules', '.cache', 'novabay-source');
const AMO_SOURCE_LIMIT = 200 * 1024 * 1024;
const SCANNABLE_SOURCE =
  /\.(cjs|mjs|css|html|js|json|md|toml|ts|tsx|txt|ya?ml)$/i;

async function filesUnder(directory, prefix = '') {
  const collected = [];
  for (const entry of await readdir(join(directory, prefix), {
    withFileTypes: true,
  })) {
    const relativePath = prefix ? `${prefix}/${entry.name}` : entry.name;
    if (sourceExclusionReason(relativePath)) continue;
    if (entry.isDirectory()) {
      collected.push(...(await filesUnder(directory, relativePath)));
    } else if (entry.isFile()) {
      collected.push(relativePath);
    }
  }
  return collected;
}

async function sha256(path) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(path)) hash.update(chunk);
  return hash.digest('hex');
}

await rm(staging, { force: true, recursive: true });
await mkdir(staging, { recursive: true });

const copied = [];
let unpackedBytes = 0;

/*
 * 商店校验器把包里任何一份 manifest.json 都算作扩展清单，多出第二份就判
 * 「包中存在多个 manifest.json」。仓库里的上游清单已经改名留档，这里再兜一道：
 * 以后重新 vendor 又把原名带回来，复制进源码包时一律改成 upstream-manifest.json，
 * 内容一字不改。
 */
const stagedPaths = new Set();
const renamedManifests = [];

function stagedPathFor(relativePath) {
  if (!/(^|\/)manifest\.json$/u.test(relativePath)) return relativePath;
  const renamed = `${relativePath.slice(0, -'manifest.json'.length)}upstream-manifest.json`;
  renamedManifests.push(`${relativePath} -> ${renamed}`);
  return renamed;
}

async function stageFile(relativePath, sourcePath) {
  const staged = stagedPathFor(relativePath);
  if (stagedPaths.has(staged)) {
    throw new Error(`The source archive would overwrite ${staged}.`);
  }
  stagedPaths.add(staged);
  const target = join(staging, staged);
  await mkdir(dirname(target), { recursive: true });
  await cp(sourcePath, target);
  unpackedBytes += (await stat(target)).size;
  copied.push(staged);
}

for (const directory of SOURCE_DIRECTORIES) {
  const sourceDirectory = join(root, directory);
  for (const within of await filesUnder(sourceDirectory)) {
    await stageFile(`${directory}/${within}`, join(sourceDirectory, within));
  }
}
for (const file of SOURCE_FILES) {
  await stageFile(file, join(root, file));
}

/* 源码包没有根清单，当扩展包上传会被商店拒绝；放一份说明，写清该传哪个文件。 */
const noteContents = sourcePackageNote(packageJson.version);
await writeFile(join(staging, SOURCE_PACKAGE_NOTE), noteContents);
unpackedBytes += Buffer.byteLength(noteContents);
copied.push(SOURCE_PACKAGE_NOTE);

if (renamedManifests.length > 0) {
  console.log(
    `上游清单改名以免与根 manifest.json 冲突：${renamedManifests.join(', ')}`,
  );
}

/* 兜底之后包里不该再有任何 manifest.json；真出现就直接失败，别产出传不上去的包。 */
const strayManifests = manifestEntriesIn(copied);
if (strayManifests.length > 0) {
  throw new Error(
    `${archiveName} must not contain any manifest.json: ${strayManifests.join(', ')}`,
  );
}

const missingRequired = [];
for (const entry of REQUIRED_SOURCE_ENTRIES) {
  if (!(await stat(join(staging, entry)).catch(() => null))) {
    missingRequired.push(entry);
  }
}
if (missingRequired.length > 0) {
  throw new Error(
    `The source archive cannot rebuild the extension without: ${missingRequired.join(', ')}`,
  );
}

await assertReleaseDirectoryClean(staging);

const secretFindings = [];
for (const relativePath of copied) {
  if (!SCANNABLE_SOURCE.test(relativePath)) continue;
  if ((await stat(join(staging, relativePath))).size > 4 * 1024 * 1024)
    continue;
  secretFindings.push(
    ...sourceSecretFindings(
      relativePath,
      await readFile(join(staging, relativePath), 'utf8'),
    ),
  );
}
if (secretFindings.some((finding) => finding.blocking)) {
  throw new Error(
    `The source archive must not contain private keys: ${secretFindings
      .filter((finding) => finding.blocking)
      .map((finding) => `${finding.path} (${finding.label})`)
      .join(', ')}`,
  );
}

await mkdir(releaseOutput, { recursive: true });
const listing = await createZipArchiveFromDirectory(staging, destination);
const absentFromArchive = copied.filter((path) => !listing.includes(path));
if (absentFromArchive.length > 0) {
  throw new Error(
    `The source archive is missing files: ${absentFromArchive.slice(0, 5).join(', ')}`,
  );
}

const zipBytes = (await stat(destination)).size;
if (zipBytes > AMO_SOURCE_LIMIT) {
  throw new Error(
    `The source archive is ${zipBytes} bytes, over the 200 MB submission limit.`,
  );
}

await rm(staging, { force: true, recursive: true });

const digest = await sha256(destination);
let checksums = '';
try {
  checksums = await readFile(checksumsPath, 'utf8');
} catch {
  checksums = '';
}
const lines = checksums
  .split('\n')
  .map((line) => line.trimEnd())
  .filter((line) => line && !line.endsWith(`  ${archiveName}`));
lines.push(`${digest}  ${archiveName}`);
lines.sort((left, right) => left.localeCompare(right));
await writeFile(checksumsPath, `${lines.join('\n')}\n`);

const megabytes = (value) => (value / (1024 * 1024)).toFixed(1);
console.log(
  `${archiveName}: ${megabytes(zipBytes)} MB (unpacked ${megabytes(unpackedBytes)} MB, ${copied.length} files) at ${destination}`,
);
console.log(`SHA256 ${digest}`);
if (secretFindings.length > 0) {
  console.log(
    `需要人工确认的疑似密钥（未阻断，多为测试夹具里的假值）：${secretFindings
      .map((finding) => `${finding.path} (${finding.label})`)
      .join(', ')}`,
  );
}
console.log('构建环境要求见 README 的「Firefox 源码审核」小节；重建命令：');
console.log('  pnpm install --frozen-lockfile');
console.log('  pnpm check');
console.log('  pnpm extension:zip');
console.log('  pnpm extension:zip:edge');
console.log(
  '  pnpm extension:zip:edge:slim  ->  Edge 瘦身档（上传卡住时用它）',
);
console.log('  pnpm extension:zip:firefox');
