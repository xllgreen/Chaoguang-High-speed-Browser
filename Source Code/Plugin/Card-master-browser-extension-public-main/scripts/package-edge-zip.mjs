import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { mkdir, readFile, stat, writeFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { archiveExtension } from './archive-extension.mjs';
import {
  applyEdgeSlimProfile,
  copyExtensionTree,
  EDGE_SLIM_MAX_ZIP_BYTES,
  formatEdgeSlimReport,
} from './edge-slim-profile.mjs';
import {
  applyEdgeStoreHygiene,
  auditStoreArchive,
  formatEdgeHygieneReport,
  formatStoreArchiveAudit,
} from './edge-store-hygiene.mjs';

const root = resolve(fileURLToPath(new URL('..', import.meta.url)));
const version = JSON.parse(
  await readFile(resolve(root, 'package.json'), 'utf8'),
).version;
// --no-build：跳过完整构建，直接把已经存在的产物压成发布包。
// --slim：产出 Edge 瘦身档；--no-builtin-wallpapers 连内置壁纸一起删。
const flags = new Set(process.argv.slice(2));
const skipBuild = flags.has('--no-build');
const slim = flags.has('--slim');
const builtinWallpapers = flags.has('--no-builtin-wallpapers');
const edgeRoot = resolve(root, 'extension-dist/edge');
const slimRoot = resolve(root, 'extension-dist/edge-slim');
const releaseOutput = resolve(root, 'release-dist');
const zipName = slim
  ? `novabay-v${version}-edge-slim.zip`
  : `novabay-v${version}-edge.zip`;
const destination = resolve(releaseOutput, zipName);
const checksumsPath = resolve(releaseOutput, 'SHA256SUMS.txt');
const megabytes = (bytes) => `${(bytes / (1024 * 1024)).toFixed(2)} MB`;

// Edge 与 Chromium 共用同一套构建分支，因此这里直接调用单目标脚本，
// 不经过多目标编排器 package-extensions.mjs。
if (!skipBuild) {
  const pack = spawnSync(process.execPath, ['scripts/package-extension.mjs'], {
    cwd: root,
    stdio: 'inherit',
    env: { ...process.env, EXTENSION_TARGET: 'edge' },
  });
  if (pack.status !== 0) process.exit(pack.status ?? 1);
}

// Edge 加载项不接受「自己就是压缩包」的文件，包内唯一的这类文件是 WOFF2 字体。
// 字体字节会原样内联回 CSS，因此图标与文字的渲染结果不变，包也不再触发那条校验。
console.log(formatEdgeHygieneReport(await applyEdgeStoreHygiene(edgeRoot)));

// 瘦身档只在副本上动刀：完整包的字节必须保持不变，否则已经算好的 SHA256 会失效。
let sourceDirectory = edgeRoot;
if (slim) {
  await copyExtensionTree(edgeRoot, slimRoot);
  sourceDirectory = slimRoot;
  console.log(
    formatEdgeSlimReport(
      await applyEdgeSlimProfile(slimRoot, { builtinWallpapers }),
    ),
  );
}

await mkdir(releaseOutput, { recursive: true });
await archiveExtension(sourceDirectory, destination);

const audit = await auditStoreArchive(destination);
if (audit.compressedEntries.length > 0) {
  throw new Error(
    `Edge 包内仍有压缩文件：${audit.compressedEntries
      .map((entry) => `${entry.name} (${entry.signature})`)
      .join(', ')}`,
  );
}
if (audit.manifestEntries.length !== 1) {
  throw new Error(
    `Edge 包必须只有一份根目录 manifest.json，实际为 ${audit.manifestEntries.length} 份。`,
  );
}
console.log(formatStoreArchiveAudit(audit));

const zipBytes = (await stat(destination)).size;
if (slim && zipBytes > EDGE_SLIM_MAX_ZIP_BYTES) {
  throw new Error(
    `瘦身档仍有 ${megabytes(zipBytes)}，超过 ${megabytes(
      EDGE_SLIM_MAX_ZIP_BYTES,
    )} 的目标。Edge 提交页面对 30 MB 以上的包有已知问题，请再删内置壁纸或缩小素材。`,
  );
}

async function sha256(path) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(path)) hash.update(chunk);
  return hash.digest('hex');
}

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
  .filter((line) => line && !line.endsWith(`  ${zipName}`));
lines.push(`${digest}  ${zipName}`);
lines.sort((left, right) => left.localeCompare(right));
await writeFile(checksumsPath, `${lines.join('\n')}\n`);

console.log(`${zipName}: ${megabytes(zipBytes)} at ${destination}`);
if (slim) {
  try {
    const fullBytes = (
      await stat(resolve(releaseOutput, `novabay-v${version}-edge.zip`))
    ).size;
    console.log(
      `对比完整包 ${megabytes(fullBytes)}：瘦身档小 ${megabytes(
        fullBytes - zipBytes,
      )}。两者功能一致，差别只在默认关闭的大过滤器、音效与挥砍特效。`,
    );
  } catch {
    console.log('完整包还没生成，暂不比较体积。');
  }
}
