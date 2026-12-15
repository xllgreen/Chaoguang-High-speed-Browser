import { open, readdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { basename, dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inflateRawSync } from 'node:zlib';

/**
 * Microsoft Edge 加载项在 2026 年加了一条包体校验：扩展包里不允许再出现「自己就是压缩包」
 * 的文件，命中时 Partner Center 报
 *   The uploaded package consists of a compressed file. Please remove the file and try
 *   uploading the package again.
 * 本项目里唯一命中的是 WOFF2 字体（WOFF2 正文用 Brotli 压缩，文件头是 wOF2 魔数）：RemixIcon
 * 的图标字体与 SponsorBlock 上游自带的 Source Sans Pro 字体。Chromium 与 Firefox 商店都不拦
 * 这条，因此本模块只在 Edge 出包前运行：把字体字节内联回引用它的 CSS，再删掉独立字体文件。
 * 字体字节一个不少，图标照常渲染，包内也不再有任何压缩文件。
 */

const CENTRAL_DIRECTORY_SIGNATURE = 0x02014b50;
const END_OF_CENTRAL_DIRECTORY_SIGNATURE = 0x06054b50;
const DEFLATE_METHOD = 8;
const SNAPSHOT_BYTES = 16;
const PRELOAD_SCRIPT_LIMIT_BYTES = 4096;
const MANIFEST_REWRITE_LIMIT_BYTES = 262_144;

/** 只列「压缩/归档格式」的魔数；WebP、MP3、MP4、WebM、WASM 都不是归档，故不列。 */
export const COMPRESSED_SIGNATURES = [
  { label: 'gzip', bytes: [0x1f, 0x8b] },
  { label: 'zip', bytes: [0x50, 0x4b, 0x03, 0x04] },
  { label: 'zip-empty-archive', bytes: [0x50, 0x4b, 0x05, 0x06] },
  { label: 'zip-spanned', bytes: [0x50, 0x4b, 0x07, 0x08] },
  { label: 'seven-zip', bytes: [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c] },
  { label: 'rar', bytes: [0x52, 0x61, 0x72, 0x21] },
  { label: 'xz', bytes: [0xfd, 0x37, 0x7a, 0x58, 0x5a, 0x00] },
  { label: 'bzip2', bytes: [0x42, 0x5a, 0x68] },
  { label: 'unix-compress', bytes: [0x1f, 0x9d] },
  { label: 'zlib', bytes: [0x78, 0x01] },
  { label: 'zlib-default', bytes: [0x78, 0x9c] },
  { label: 'zlib-best', bytes: [0x78, 0xda] },
  { label: 'zstd', bytes: [0x28, 0xb5, 0x2f, 0xfd] },
  { label: 'lz4', bytes: [0x04, 0x22, 0x4d, 0x18] },
  { label: 'woff', bytes: [0x77, 0x4f, 0x46, 0x46] },
  { label: 'woff2', bytes: [0x77, 0x4f, 0x46, 0x32] },
];

const CSS_URL_PATTERN = /url\(\s*(?:"([^"]*)"|'([^']*)'|([^)\s]*))\s*\)/gu;
const CSS_FORMAT_PATTERN = /^\s*format\(\s*(?:"[^"]*"|'[^']*'|[^)]*)\)/iu;

export function compressedSignatureLabel(head) {
  for (const { bytes, label } of COMPRESSED_SIGNATURES) {
    if (head.length < bytes.length) {
      continue;
    }
    if (bytes.every((byte, index) => head[index] === byte)) {
      return label;
    }
  }
  return null;
}

async function walkFiles(directory, prefix = '') {
  const found = [];
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    const relativePath = prefix ? `${prefix}/${entry.name}` : entry.name;
    if (entry.isDirectory()) {
      found.push(
        ...(await walkFiles(resolve(directory, entry.name), relativePath)),
      );
    } else if (entry.isFile()) {
      found.push(relativePath);
    }
  }
  return found;
}

async function readHead(path, length = SNAPSHOT_BYTES) {
  const handle = await open(path, 'r');
  try {
    const buffer = Buffer.alloc(length);
    const { bytesRead } = await handle.read(buffer, 0, length, 0);
    return buffer.subarray(0, bytesRead);
  } finally {
    await handle.close();
  }
}

/** 目录形态的合规自检：返回所有「自己就是压缩包」的文件。 */
export async function findCompressedFilesInDirectory(directory) {
  const offenders = [];
  for (const relativePath of await walkFiles(directory)) {
    const label = compressedSignatureLabel(
      await readHead(resolve(directory, relativePath)),
    );
    if (label) {
      offenders.push({ path: relativePath, signature: label });
    }
  }
  return offenders.sort((left, right) => left.path.localeCompare(right.path));
}

function decodedUrlTarget(match) {
  return (match[1] ?? match[2] ?? match[3] ?? '').trim();
}

function withoutQueryAndFragment(target) {
  return target.split(/[?#]/, 1)[0];
}

function isWoff2Target(target) {
  return Boolean(target) && target.toLowerCase().endsWith('.woff2');
}

function fontDataUrl(bytes) {
  return `url("data:font/woff2;base64,${bytes.toString('base64')}")`;
}

/**
 * 内置字体：url() 换成 data: URL，紧跟的 format() 原样保留，字体照常生效。
 * 上游 CSS 还引用着十个没有内置的字体文件：连同 format() 一起删掉，既不留 404，
 * 也不会剩下 `local(...) format('woff2')` 这种非法声明。
 */
async function inlineCssFontReferences(directory, fontTargets) {
  const droppedReferences = [];
  const inlined = [];
  for (const relativePath of (await walkFiles(directory)).filter((path) =>
    path.endsWith('.css'),
  )) {
    const absolutePath = resolve(directory, relativePath);
    const source = await readFile(absolutePath, 'utf8');
    const matches = [...source.matchAll(CSS_URL_PATTERN)];
    if (matches.length === 0) {
      continue;
    }
    let text = source;
    for (const match of matches.reverse()) {
      const target = withoutQueryAndFragment(decodedUrlTarget(match));
      if (!isWoff2Target(target) || target.startsWith('data:')) {
        continue;
      }
      const tokenStart = match.index;
      const tokenEnd = tokenStart + match[0].length;
      const referenced = resolve(dirname(absolutePath), target);
      const packagedAs = fontTargets.get(referenced);
      if (packagedAs !== undefined) {
        const bytes = await readFile(referenced);
        text =
          text.slice(0, tokenStart) + fontDataUrl(bytes) + text.slice(tokenEnd);
        inlined.push({
          bytes: bytes.length,
          css: relativePath,
          font: packagedAs,
        });
        continue;
      }
      const formatSuffix = CSS_FORMAT_PATTERN.exec(text.slice(tokenEnd));
      let start = tokenStart;
      let end = tokenEnd + (formatSuffix ? formatSuffix[0].length : 0);
      if (text.slice(start - 2, start) === ', ') {
        start -= 2;
      } else if (text.slice(end, end + 2) === ', ') {
        end += 2;
      } else {
        // src 里只有这一个来源，删空会让整条 @font-face 失效，保守起见保持原样。
        continue;
      }
      text = text.slice(0, start) + text.slice(end);
      droppedReferences.push({ css: relativePath, font: target });
    }
    if (text === source) {
      continue;
    }
    await writeFile(absolutePath, text, 'utf8');
    const leftovers = [...text.matchAll(CSS_URL_PATTERN)]
      .map((match) => withoutQueryAndFragment(decodedUrlTarget(match)))
      .filter((target) => isWoff2Target(target) && !target.startsWith('data:'));
    if (leftovers.length > 0) {
      throw new Error(
        `${relativePath} 里仍然引用独立字体文件：${leftovers.join(', ')}`,
      );
    }
  }
  return { droppedReferences, inlined };
}

const NEUTRALIZED_PRELOAD_SOURCE =
  '/* Edge 包内没有独立的 woff2 文件，图标字体已经内联进 remixicon.css，这里不再预加载。 */\n(function () {});\n';

/** 只处理小体积的字体预加载分片，大型 bundle 里没有引用独立字体的路径常量。 */
async function neutralizeFontPreloads(directory, removedPaths) {
  const neutralized = [];
  for (const relativePath of (await walkFiles(directory)).filter((path) =>
    path.endsWith('.js'),
  )) {
    const absolutePath = resolve(directory, relativePath);
    const metadata = await stat(absolutePath);
    if (metadata.size > PRELOAD_SCRIPT_LIMIT_BYTES) {
      continue;
    }
    const source = await readFile(absolutePath, 'utf8');
    const referencesRemovedFont = [...removedPaths].some(
      (removedPath) =>
        source.includes(removedPath) || source.includes(`/${removedPath}`),
    );
    if (!referencesRemovedFont) {
      continue;
    }
    await writeFile(absolutePath, NEUTRALIZED_PRELOAD_SOURCE, 'utf8');
    neutralized.push(relativePath);
  }
  return neutralized;
}

function stripFontResourceArrays(value, collector, pathLabel) {
  if (Array.isArray(value)) {
    for (const [index, item] of value.entries()) {
      stripFontResourceArrays(item, collector, `${pathLabel}[${index}]`);
    }
    return;
  }
  if (!value || typeof value !== 'object') {
    return;
  }
  for (const [key, item] of Object.entries(value)) {
    const label = pathLabel ? `${pathLabel}.${key}` : key;
    if (key === 'resources' && Array.isArray(item)) {
      value[key] = item.filter((resource) => {
        if (typeof resource !== 'string') {
          return true;
        }
        const target = withoutQueryAndFragment(resource);
        if (!isWoff2Target(target)) {
          return true;
        }
        collector.push(`${label}: ${resource}`);
        return false;
      });
      continue;
    }
    stripFontResourceArrays(item, collector, label);
  }
}

/**
 * 上游清单的副本里还列着那几个字体文件。运行时代码不读这份文件，但留着会让审核人以为
 * 包里少了资源，所以一并删掉对应条目。
 */
async function filterManifestFontEntries(directory) {
  const filtered = [];
  for (const relativePath of (await walkFiles(directory)).filter((path) => {
    const name = basename(path);
    return name === 'manifest.json' || name === 'upstream-manifest.json';
  })) {
    const absolutePath = resolve(directory, relativePath);
    const metadata = await stat(absolutePath);
    if (
      metadata.size > MANIFEST_REWRITE_LIMIT_BYTES ||
      !(await readFile(absolutePath, 'utf8')).includes('.woff2')
    ) {
      continue;
    }
    const collector = [];
    const parsed = JSON.parse(await readFile(absolutePath, 'utf8'));
    stripFontResourceArrays(parsed, collector, '');
    if (collector.length === 0) {
      continue;
    }
    await writeFile(
      absolutePath,
      `${JSON.stringify(parsed, null, 2)}\n`,
      'utf8',
    );
    filtered.push({ entries: collector, path: relativePath });
  }
  return filtered;
}

/**
 * 就地整理 Edge 产物目录，让包内不再有任何「自己就是压缩包」的文件。幂等：处理过的目录
 * 再跑一次只会得到「什么都没做」的结果。
 */
export async function applyEdgeStoreHygiene(directory) {
  const before = await findCompressedFilesInDirectory(directory);
  const woff2Files = before
    .filter((offender) => offender.signature === 'woff2')
    .map((offender) => offender.path);
  if (woff2Files.length === 0) {
    return {
      directory,
      droppedReferences: [],
      filteredManifests: [],
      inlineBytes: 0,
      inlined: [],
      neutralizedScripts: [],
      otherCompressedFiles: before,
      removedFonts: [],
    };
  }
  const fontTargets = new Map(
    woff2Files.map((relativePath) => [
      resolve(directory, relativePath),
      relativePath,
    ]),
  );
  const { droppedReferences, inlined } = await inlineCssFontReferences(
    directory,
    fontTargets,
  );
  for (const relativePath of woff2Files) {
    await rm(resolve(directory, relativePath), { force: true });
  }
  const neutralizedScripts = await neutralizeFontPreloads(
    directory,
    new Set(woff2Files),
  );
  const filteredManifests = await filterManifestFontEntries(directory);
  const otherCompressedFiles = await findCompressedFilesInDirectory(directory);
  if (otherCompressedFiles.length > 0) {
    throw new Error(
      `Edge 产物目录仍含压缩文件：${otherCompressedFiles
        .map((offender) => `${offender.path} (${offender.signature})`)
        .join(', ')}`,
    );
  }
  return {
    directory,
    droppedReferences,
    filteredManifests,
    inlineBytes: inlined.reduce((total, item) => total + item.bytes, 0),
    inlined,
    neutralizedScripts,
    otherCompressedFiles,
    removedFonts: woff2Files,
  };
}

export function formatEdgeHygieneReport(report) {
  if (report.removedFonts.length === 0) {
    return 'Edge 包合规处理：产物目录里本来就没有压缩文件，未作改动。';
  }
  const lines = [
    `Edge 包合规处理：把 ${report.inlined.length} 个 WOFF2 字体（${(
      report.inlineBytes / 1024
    ).toFixed(1)} KB）内联进 CSS，删除 ${
      report.removedFonts.length
    } 个独立字体文件。`,
  ];
  for (const item of report.inlined) {
    lines.push(`  内联 ${item.font} -> ${item.css}`);
  }
  if (report.droppedReferences.length > 0) {
    lines.push(
      `  删除上游 CSS 里 ${report.droppedReferences.length} 条指向未内置字体的引用`,
    );
  }
  for (const path of report.neutralizedScripts) {
    lines.push(`  停用字体预加载脚本 ${path}`);
  }
  for (const manifest of report.filteredManifests) {
    lines.push(
      `  ${manifest.path} 去掉 ${manifest.entries.length} 条 web_accessible_resources 字体条目`,
    );
  }
  return lines.join('\n');
}

function readCentralDirectory(buffer) {
  let endOffset = -1;
  for (let index = buffer.length - 22; index >= 0; index -= 1) {
    if (buffer.readUInt32LE(index) === END_OF_CENTRAL_DIRECTORY_SIGNATURE) {
      endOffset = index;
      break;
    }
  }
  if (endOffset < 0) {
    throw new Error('不是可识别的 ZIP 包：找不到中央目录结束记录。');
  }
  const entryCount = buffer.readUInt16LE(endOffset + 10);
  const directoryEnd =
    buffer.readUInt32LE(endOffset + 16) + buffer.readUInt32LE(endOffset + 12);
  let cursor = buffer.readUInt32LE(endOffset + 16);
  const entries = [];
  for (let index = 0; index < entryCount && cursor < directoryEnd; index += 1) {
    if (buffer.readUInt32LE(cursor) !== CENTRAL_DIRECTORY_SIGNATURE) {
      throw new Error('ZIP 中央目录结构异常。');
    }
    const nameLength = buffer.readUInt16LE(cursor + 28);
    const localOffset = buffer.readUInt32LE(cursor + 42);
    entries.push({
      compressedSize: buffer.readUInt32LE(cursor + 20),
      dataStart:
        localOffset +
        30 +
        buffer.readUInt16LE(localOffset + 26) +
        buffer.readUInt16LE(localOffset + 28),
      method: buffer.readUInt16LE(cursor + 10),
      name: buffer
        .toString('utf8', cursor + 46, cursor + 46 + nameLength)
        .replaceAll('\\', '/'),
      uncompressedSize: buffer.readUInt32LE(cursor + 24),
    });
    cursor +=
      46 +
      nameLength +
      buffer.readUInt16LE(cursor + 30) +
      buffer.readUInt16LE(cursor + 32);
  }
  return entries;
}

function headBytesOf(buffer, entry) {
  const raw = buffer.subarray(
    entry.dataStart,
    entry.dataStart + entry.compressedSize,
  );
  if (entry.method !== DEFLATE_METHOD) {
    return raw;
  }
  try {
    return inflateRawSync(raw, { maxOutputLength: 4_194_304 }).subarray(
      0,
      SNAPSHOT_BYTES,
    );
  } catch {
    return Buffer.alloc(0);
  }
}

/** ZIP 形态的合规自检：Edge、Chrome、Firefox 上传前都能用，只报告事实，不改任何东西。 */
export async function auditStoreArchive(zipPath) {
  const buffer = await readFile(zipPath);
  const entries = readCentralDirectory(buffer);
  const files = entries.filter((entry) => !entry.name.endsWith('/'));
  const compressedEntries = [];
  for (const entry of files) {
    const label = compressedSignatureLabel(headBytesOf(buffer, entry));
    if (label) {
      compressedEntries.push({
        name: entry.name,
        signature: label,
        size: entry.compressedSize,
      });
    }
  }
  return {
    archiveBytes: buffer.length,
    compressedEntries,
    entryCount: entries.length,
    fileCount: files.length,
    manifestEntries: files
      .filter((entry) => basename(entry.name) === 'manifest.json')
      .map((entry) => entry.name)
      .sort(),
    totalUncompressedBytes: files.reduce(
      (total, entry) => total + entry.uncompressedSize,
      0,
    ),
    zipPath,
  };
}

export function formatStoreArchiveAudit(audit) {
  const megabytes = (bytes) => (bytes / 1048576).toFixed(2);
  const lines = [
    `${basename(audit.zipPath)}：${megabytes(audit.archiveBytes)} MB，${
      audit.fileCount
    } 个文件（解压后 ${megabytes(audit.totalUncompressedBytes)} MB）。`,
    `  manifest.json 数量：${audit.manifestEntries.length} (${
      audit.manifestEntries.join(', ') || '无'
    })`,
    `  包内压缩文件：${audit.compressedEntries.length} 个`,
  ];
  for (const entry of audit.compressedEntries) {
    lines.push(
      `    ${entry.name}  ${(entry.size / 1024).toFixed(
        1,
      )} KB  魔数 ${entry.signature}`,
    );
  }
  return lines.join('\n');
}

async function runCli(argv) {
  const [first, second] = argv;
  if (first === '--verify-zip') {
    if (!second) {
      throw new Error('--verify-zip 后面要跟一个 zip 文件路径。');
    }
    const audit = await auditStoreArchive(resolve(second));
    console.log(formatStoreArchiveAudit(audit));
    if (
      audit.compressedEntries.length > 0 ||
      audit.manifestEntries.length > 1
    ) {
      console.error('商店包自检未通过：请按上面的清单处理后再上传。');
      process.exitCode = 1;
    }
    return;
  }
  if (first && !first.startsWith('-')) {
    const report = await applyEdgeStoreHygiene(resolve(first));
    console.log(formatEdgeHygieneReport(report));
    return;
  }
  console.log(
    [
      '用法：',
      '  node scripts/edge-store-hygiene.mjs <Edge 产物目录>',
      '  node scripts/edge-store-hygiene.mjs --verify-zip <zip 文件>',
    ].join('\n'),
  );
}

if (
  process.argv[1] &&
  resolve(fileURLToPath(import.meta.url)) === resolve(process.argv[1])
) {
  await runCli(process.argv.slice(2));
}
