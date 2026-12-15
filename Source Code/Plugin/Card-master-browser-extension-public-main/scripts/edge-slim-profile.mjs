import { execFile } from 'node:child_process';
import {
  cp,
  mkdir,
  mkdtemp,
  readdir,
  readFile,
  rm,
  stat,
  writeFile,
} from 'node:fs/promises';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(fileURLToPath(new URL('..', import.meta.url)));

/**
 * Edge 加载项瘦身档。
 *
 * Microsoft Edge 加载项的上传通道对 30 MB 以上的包体有已知问题：社区里 34 MB / 657
 * 文件的包反复卡在 0% 或直接超时（MicrosoftEdge/Extensions #398、#463、#603、#666）。
 * 本项目恰好有两块「看着必须留、其实可以不留」的体积：
 *
 *   1. 默认关闭的 AdGuard 大列表。浏览器给每个扩展只保证 30,000 条「已启用」静态规则，
 *      而 AdGuard 基础过滤器单独就有 75,777 条，用户在界面里打开它也必然失败，
 *      于是这些开关只是占地方。删掉文件、同步安装清单与各 JS 包里内联的过滤器目录，
 *      设置界面不再显示这些必然失败的开关。
 *   2. 音效与拦截挥砍特效。音效默认静音、素材加载失败会被 Promise.allSettled 吞掉；
 *      特效视频遇到 error 事件自行移除。删掉它们只是少一层花哨，功能不受影响。
 *
 * 完整包不受影响：脚本只在副本目录上操作，可选的内置壁纸删除需要显式开启。
 */
export const EDGE_SLIM_REMOVED_FILTER_IDS = Object.freeze([
  2, 3, 4, 18, 19, 256, 257,
]);

/** 音效与挥砍特效所在的目录，按扩展名匹配素材，避免误删同目录的静态图。 */
export const EDGE_SLIM_MEDIA_DIRECTORIES = Object.freeze([
  'project-assets/userscript-deck/audio',
  'project-assets/userscript-deck/visual/content-blocking-vfx',
]);

export const EDGE_SLIM_MEDIA_EXTENSIONS = Object.freeze([
  '.m4a',
  '.mov',
  '.mp3',
  '.mp4',
  '.oga',
  '.ogg',
  '.opus',
  '.wav',
  '.webm',
]);

/** 新标签页默认已经改用 Bing 每日壁纸接口，内置壁纸只有在显式要求时才删。 */
export const EDGE_SLIM_WALLPAPER_DIRECTORY = 'vendor/lumno/wallpapers';

/** 瘦身档的目标体积：留出缓冲，超过就报错，别默默产出一个传不上去的包。 */
export const EDGE_SLIM_MAX_ZIP_BYTES = 30_000_000;

/** 内联过滤器目录只存在于自己编译的 JS 包里，上游代码一律不碰。 */
const PRUNABLE_DIRECTORY_SEGMENTS = new Set([
  'vendor',
  'web-accessible-resources',
]);
const CATALOG_ARRAY_MARKERS = ['defaultEnabled', 'filterId'];

// 三种引号用字符码列出，省得比较串里到处是引号套引号。
const STRING_QUOTES = new Set([
  String.fromCharCode(34),
  String.fromCharCode(39),
  String.fromCharCode(96),
]);
const READABLE_BUNDLE_LIMIT_BYTES = 8_000_000;

async function walkFiles(directory, prefix = '') {
  const collected = [];
  let entries;
  try {
    entries = await readdir(join(directory, prefix), { withFileTypes: true });
  } catch {
    return collected;
  }
  for (const entry of entries) {
    const relativePath = prefix ? `${prefix}/${entry.name}` : entry.name;
    const absolutePath = join(directory, relativePath);
    if (entry.isDirectory()) {
      collected.push(...(await walkFiles(directory, relativePath)));
      continue;
    }
    if (!entry.isFile()) continue;
    collected.push({
      bytes: (await stat(absolutePath)).size,
      path: relativePath,
    });
  }
  return collected;
}

/** 复制出一份独立的产物树，保证完整包目录 extension-dist/edge 一个字节都不动。 */
export async function copyExtensionTree(source, destination) {
  await rm(destination, { force: true, recursive: true });
  await mkdir(resolve(destination, '..'), { recursive: true });
  await cp(source, destination, { recursive: true });
  return destination;
}

/**
 * 剪内联目录等于改代码，因此先让 Node 解析一遍再落盘。node --check 只解析不执行，
 * 认 .mjs 为模块，import 与 export 都能过；解析失败就抛错，绝不留下半个坏包。
 */
async function assertPrunedBundleParses(directory, name, code) {
  const staging = await mkdtemp(join(directory, '.edge-slim-parse-'));
  const sample = join(
    staging,
    `${name.replaceAll(/[^A-Za-z0-9._-]/g, '_')}.mjs`,
  );
  try {
    await writeFile(sample, code);
    await new Promise((settle, rejectParse) => {
      execFile(process.execPath, ['--check', sample], (error) => {
        if (error) {
          rejectParse(
            new Error(`${name} 剪枝后无法解析，已放弃写入：${error.message}`),
          );
          return;
        }
        settle();
      });
    });
  } finally {
    await rm(staging, { force: true, recursive: true });
  }
}

function skipStringLiteral(code, index) {
  const quote = code[index];
  let cursor = index + 1;
  while (cursor < code.length) {
    const character = code[cursor];
    if (character === '\\') {
      cursor += 2;
      continue;
    }
    if (character === quote) return cursor + 1;
    cursor += 1;
  }
  return -1;
}

/** 只认「var 名字 = [...]」这种赋值，并要求数组里同时出现 filterId 与 defaultEnabled。 */
function catalogRangeFromOpen(code, open) {
  if (!code.slice(0, open).trimEnd().endsWith('=')) return null;
  let depth = 0;
  let cursor = open;
  while (cursor < code.length) {
    const character = code[cursor];
    if (STRING_QUOTES.has(character)) {
      const jumped = skipStringLiteral(code, cursor);
      if (jumped < 0) return null;
      cursor = jumped;
      continue;
    }
    if (character === '[' || character === '{' || character === '(') {
      depth += 1;
    } else if (character === ']' || character === '}' || character === ')') {
      depth -= 1;
      if (depth === 0) {
        const arrayText = code.slice(open, cursor + 1);
        if (
          !CATALOG_ARRAY_MARKERS.every((marker) => arrayText.includes(marker))
        ) {
          return null;
        }
        return { close: cursor, open };
      }
    }
    cursor += 1;
  }
  return null;
}

/**
 * 从某个过滤器标识向前找到承载它的那个数组字面量。字符串里也会出现方括号，因此逐个候选
 * 开括号向前试，并要求命中的数组真的把该标识包在里面，避免动到别处恰好同名的代码。
 */
function catalogArrayRange(code, anchorIndex) {
  let searchEnd = anchorIndex;
  for (let attempt = 0; attempt < 32; attempt += 1) {
    const open = code.lastIndexOf('[', searchEnd);
    if (open < 0) return null;
    const range = catalogRangeFromOpen(code, open);
    if (range && anchorIndex <= range.close) return range;
    searchEnd = open - 1;
  }
  return null;
}

function splitTopLevelElements(code, open, close) {
  const elements = [];
  let depth = 0;
  let start = open + 1;
  let cursor = open + 1;
  while (cursor < close) {
    const character = code[cursor];
    if (STRING_QUOTES.has(character)) {
      const jumped = skipStringLiteral(code, cursor);
      if (jumped < 0) return null;
      cursor = jumped;
      continue;
    }
    if (character === '[' || character === '{' || character === '(') {
      depth += 1;
    } else if (character === ']' || character === '}' || character === ')') {
      depth -= 1;
    } else if (character === ',' && depth === 0) {
      elements.push(code.slice(start, cursor));
      start = cursor + 1;
    }
    cursor += 1;
  }
  const tail = code.slice(start, close);
  if (tail.trim() !== '') elements.push(tail);
  return elements;
}

function renderCatalogArray(elements, pretty) {
  if (elements.length === 0) return '[]';
  if (!pretty) return `[${elements.join(',')}]`;
  return `[\n\t${elements.join(',\n\t')}\n]`;
}

/**
 * 删掉打包产物里内联的过滤器目录条目。压缩与未压缩两种写法都支持：数组内容按顶层逗号
 * 切开后逐条判断，命中的整条丢掉，其余原样保留，因此随包分发的过滤器顺序与文案不变。
 */
export function pruneInlinedFilterCatalog(source, removedCatalogIds) {
  const ranges = new Map();
  for (const catalogId of removedCatalogIds) {
    let index = source.indexOf(catalogId);
    while (index >= 0) {
      const range = catalogArrayRange(source, index);
      if (range) ranges.set(`${range.open}:${range.close}`, range);
      index = source.indexOf(catalogId, index + catalogId.length);
    }
  }
  if (ranges.size === 0) {
    return { arrays: 0, code: source, removed: [] };
  }
  let code = source;
  const removed = [];
  let arrays = 0;
  for (const range of [...ranges.values()].sort(
    (left, right) => right.open - left.open,
  )) {
    const arrayText = code.slice(range.open, range.close + 1);
    const elements = splitTopLevelElements(code, range.open, range.close);
    const kept = [];
    for (const element of elements) {
      const catalogId = removedCatalogIds.find((candidate) =>
        element.includes(candidate),
      );
      if (catalogId) {
        removed.push(catalogId);
        continue;
      }
      kept.push(element.trim());
    }
    code =
      code.slice(0, range.open) +
      renderCatalogArray(kept, arrayText.includes('\n')) +
      code.slice(range.close + 1);
    arrays += 1;
  }
  return { arrays, code, removed: [...new Set(removed)] };
}

async function readFilterCatalog(options) {
  if (Array.isArray(options.filterCatalog)) return options.filterCatalog;
  const catalogPath = options.filterCatalogPath
    ? resolve(options.filterCatalogPath)
    : resolve(root, 'src/content-blocking/domain/filter-catalog.json');
  return JSON.parse(await readFile(catalogPath, 'utf8'));
}

function rulesetDirectory(filterId) {
  return `filters/declarative/ruleset_${filterId}/`;
}

async function deleteFiles(directory, files, report, bucket) {
  for (const file of files) {
    await rm(join(directory, file.path), { force: true });
    report.removedAssets.push({ bytes: file.bytes, path: file.path });
    if (bucket) report[bucket] += file.bytes;
  }
}

function isPrunableBundle(path) {
  if (!path.endsWith('.js')) return false;
  const head = path.split('/')[0];
  return !PRUNABLE_DIRECTORY_SEGMENTS.has(head);
}

/**
 * 在已经合规化的 Edge 产物目录上就地瘦身。调用方应当先跑 edge-store-hygiene.mjs，
 * 本函数只负责删素材、删规则集、改清单与改内联目录，并在收尾时复检。
 */
export async function applyEdgeSlimProfile(directory, options = {}) {
  const removedFilterIds = new Set(
    options.removedFilterIds ?? EDGE_SLIM_REMOVED_FILTER_IDS,
  );
  const catalog = (await readFilterCatalog(options)).filter((filter) =>
    removedFilterIds.has(filter.filterId),
  );
  const catalogIds = catalog.map((filter) => filter.id);
  const report = {
    arrays: 0,
    directory,
    prunedBundles: [],
    removedAssets: [],
    removedBytes: 0,
    removedFilters: [],
    mediaBytes: 0,
    removedRulesets: [],
    skipped: [],
    wallpapersBytes: 0,
    wallpapersRemoved: [],
  };
  const manifestPath = join(directory, 'manifest.json');
  const manifestText = await readFile(manifestPath, 'utf8');
  const manifest = JSON.parse(manifestText);
  const ruleResources = manifest?.declarative_net_request?.rule_resources;
  if (!Array.isArray(ruleResources)) {
    report.skipped.push('安装清单里没有 declarativeNetRequest 静态规则集');
  } else {
    for (const filter of catalog) {
      const id = `ruleset_${filter.filterId}`;
      const resource = ruleResources.find((entry) => entry.id === id);
      if (!resource) {
        report.skipped.push(`${id} 已不在安装清单里`);
        continue;
      }
      if (resource.enabled === true) {
        throw new Error(
          `${id}（${filter.name}）在安装清单里是默认启用，瘦身档不允许删除正在使用的过滤器。`,
        );
      }
      const directoryPrefix = rulesetDirectory(filter.filterId);
      const resourcePath = String(resource.path ?? '');
      if (!resourcePath.startsWith(directoryPrefix)) {
        throw new Error(
          `${id} 的规则文件不在 ${directoryPrefix} 下，瘦身档拒绝猜测路径。`,
        );
      }
      const absolutePath = join(directory, resourcePath);
      let rules = 0;
      try {
        rules = JSON.parse(await readFile(absolutePath, 'utf8')).length;
      } catch {
        report.skipped.push(`${id} 的规则文件已经不在了`);
      }
      const files = (await walkFiles(directory)).filter((file) =>
        file.path.startsWith(directoryPrefix),
      );
      await deleteFiles(directory, files, report);
      await rm(resolve(directory, directoryPrefix), {
        force: true,
        recursive: true,
      });
      report.removedRulesets.push({ id, path: resourcePath });
      report.removedFilters.push({
        bytes: files.reduce((total, file) => total + file.bytes, 0),
        catalogId: filter.id,
        filterId: filter.filterId,
        name: filter.name,
        rules,
      });
    }
    if (report.removedRulesets.length > 0) {
      const removedIds = new Set(report.removedRulesets.map((row) => row.id));
      manifest.declarative_net_request.rule_resources = ruleResources.filter(
        (entry) => !removedIds.has(entry.id),
      );
      await writeFile(
        manifestPath,
        `${JSON.stringify(manifest, null, 2)}${manifestText.endsWith('\n') ? '\n' : ''}`,
      );
    }
  }

  for (const mediaDirectory of EDGE_SLIM_MEDIA_DIRECTORIES) {
    const files = (await walkFiles(directory, mediaDirectory)).filter((file) =>
      EDGE_SLIM_MEDIA_EXTENSIONS.some((extension) =>
        file.path.toLowerCase().endsWith(extension),
      ),
    );
    await deleteFiles(directory, files, report, 'mediaBytes');
  }

  if (options.builtinWallpapers === true) {
    const files = await walkFiles(directory, EDGE_SLIM_WALLPAPER_DIRECTORY);
    report.wallpapersRemoved = files.map((file) => file.path);
    await deleteFiles(directory, files, report, 'wallpapersBytes');
  }

  report.removedBytes = report.removedAssets.reduce(
    (total, file) => total + file.bytes,
    0,
  );

  if (catalogIds.length > 0) {
    const bundles = (await walkFiles(directory)).filter(
      (file) =>
        isPrunableBundle(file.path) &&
        file.bytes <= READABLE_BUNDLE_LIMIT_BYTES,
    );
    for (const bundle of bundles) {
      const absolutePath = join(directory, bundle.path);
      const source = await readFile(absolutePath, 'utf8');
      const pruned = pruneInlinedFilterCatalog(source, catalogIds);
      if (pruned.arrays === 0) continue;
      await assertPrunedBundleParses(directory, bundle.path, pruned.code);
      await writeFile(absolutePath, pruned.code);
      report.arrays += pruned.arrays;
      report.prunedBundles.push({ path: bundle.path, removed: pruned.removed });
    }
  }

  await verifyEdgeSlimProfile(directory, { catalogIds, report });
  return report;
}

async function verifyEdgeSlimProfile(directory, { catalogIds, report }) {
  const failures = [];
  const files = await walkFiles(directory);
  const present = new Set(files.map((file) => file.path));
  const manifest = JSON.parse(
    await readFile(join(directory, 'manifest.json'), 'utf8'),
  );
  for (const resource of manifest?.declarative_net_request?.rule_resources ??
    []) {
    if (!present.has(String(resource.path ?? ''))) {
      failures.push(`安装清单引用了不存在的规则文件 ${resource.path}`);
    }
  }
  for (const removed of report.removedRulesets) {
    if (present.has(removed.path)) {
      failures.push(`规则文件 ${removed.path} 没有被删除`);
    }
    if (
      (manifest?.declarative_net_request?.rule_resources ?? []).some(
        (entry) => entry.id === removed.id,
      )
    ) {
      failures.push(`安装清单里仍然列着 ${removed.id}`);
    }
  }
  for (const mediaDirectory of EDGE_SLIM_MEDIA_DIRECTORIES) {
    for (const file of files.filter((entry) =>
      entry.path.startsWith(`${mediaDirectory}/`),
    )) {
      if (
        EDGE_SLIM_MEDIA_EXTENSIONS.some((extension) =>
          file.path.toLowerCase().endsWith(extension),
        )
      ) {
        failures.push(`素材 ${file.path} 没有被删除`);
      }
    }
  }
  if (report.wallpapersRemoved.length > 0) {
    for (const path of report.wallpapersRemoved) {
      if (present.has(path)) failures.push(`内置壁纸 ${path} 没有被删除`);
    }
  }
  for (const bundle of files.filter(
    (file) =>
      isPrunableBundle(file.path) && file.bytes <= READABLE_BUNDLE_LIMIT_BYTES,
  )) {
    const source = await readFile(join(directory, bundle.path), 'utf8');
    for (const catalogId of catalogIds) {
      if (source.includes(catalogId)) {
        failures.push(`${bundle.path} 里仍然列着已下架的过滤器 ${catalogId}`);
      }
    }
  }
  if (failures.length > 0) {
    throw new Error(
      `Edge 瘦身档自检失败：\n${failures.map((line) => `  - ${line}`).join('\n')}`,
    );
  }
}

const megabytes = (bytes) => `${(bytes / 1_048_576).toFixed(2)} MB`;

export function formatEdgeSlimReport(report) {
  const lines = [];
  const mediaAssets = report.removedAssets.filter((file) =>
    file.path.startsWith('project-assets/'),
  ).length;
  if (report.removedFilters.length > 0) {
    lines.push(
      `Edge 瘦身档：下架 ${report.removedFilters.length} 个默认关闭且超出浏览器规则额度的过滤器（${megabytes(
        report.removedFilters.reduce(
          (total, filter) => total + filter.bytes,
          0,
        ),
      )}）。`,
    );
    for (const filter of report.removedFilters) {
      lines.push(
        `  下架 ${filter.name}（ruleset_${filter.filterId}，${filter.rules.toLocaleString()} 条规则，${megabytes(filter.bytes)}）`,
      );
    }
  }
  if (mediaAssets > 0) {
    lines.push(
      `  删除音效与挥砍特效素材 ${mediaAssets} 个，${megabytes(
        report.mediaBytes,
      )}（音效默认静音，特效加载失败会自动跳过）`,
    );
  }
  if (report.wallpapersRemoved.length > 0) {
    lines.push(
      `  删除内置壁纸 ${report.wallpapersRemoved.length} 个，改用 Bing 每日壁纸`,
    );
  }
  for (const bundle of report.prunedBundles) {
    lines.push(
      `  ${bundle.path} 的内联过滤器目录去掉 ${bundle.removed.length} 条开关`,
    );
  }
  if (report.removedBytes === 0 && report.prunedBundles.length === 0) {
    return 'Edge 瘦身档：目录已经是瘦身结果，没有需要再删除的内容。';
  }
  lines.push(`  合计释放 ${megabytes(report.removedBytes)}`);
  if (report.skipped.length > 0) {
    lines.push(`  跳过：${report.skipped.join('，')}`);
  }
  return lines.join('\n');
}

async function runCli(argv) {
  const target = argv.find((argument) => !argument.startsWith('-'));
  if (!target) {
    console.log(
      [
        '用法：',
        '  node scripts/edge-slim-profile.mjs <Edge 产物目录> [--no-builtin-wallpapers]',
        '',
        '注意：脚本按用户要求只处理副本目录，正式流程请用',
        '  node scripts/package-edge-zip.mjs --slim',
      ].join('\n'),
    );
    return;
  }
  const report = await applyEdgeSlimProfile(resolve(target), {
    builtinWallpapers: argv.includes('--no-builtin-wallpapers'),
  });
  console.log(formatEdgeSlimReport(report));
}

if (
  process.argv[1] &&
  resolve(fileURLToPath(import.meta.url)) === resolve(process.argv[1])
) {
  await runCli(process.argv.slice(2));
}
