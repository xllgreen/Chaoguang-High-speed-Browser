import { releaseArtifactPathIssue } from './release-artifacts.mjs';

/**
 * Firefox 附加组件上架要求提交「可读源码」：包内允许出现压缩产物，但必须能由源码
 * 完整重建，因此源码包只带源文件，不带依赖、构建产物、私钥与浏览器签名目录。
 */
export const SOURCE_DIRECTORIES = [
  '.github',
  'assets',
  'extension',
  'safari',
  'scripts',
  'src',
  'vendor',
];

export const SOURCE_FILES = [
  '.gitattributes',
  '.gitleaks.toml',
  '.gitignore',
  'LICENSE',
  'README.md',
  'THIRD_PARTY_NOTICES.md',
  'biome.json',
  'package.json',
  'pnpm-lock.yaml',
  'pnpm-workspace.yaml',
  'tsconfig.json',
  'upstreams.json',
  'vitest.config.ts',
];

/** 审核者只需要这些文件就能重建扩展，缺任何一个都说明源码包不完整。 */
export const REQUIRED_SOURCE_ENTRIES = [
  'LICENSE',
  'README.md',
  'THIRD_PARTY_NOTICES.md',
  'extension/manifest.chromium.json',
  'extension/manifest.common.json',
  'extension/manifest.edge.json',
  'extension/manifest.firefox.json',
  'package.json',
  'pnpm-lock.yaml',
  'scripts/package-chromium-zip.mjs',
  'scripts/edge-slim-profile.mjs',
  'scripts/edge-store-hygiene.mjs',
  'scripts/package-edge-zip.mjs',
  'scripts/package-extension.mjs',
  'scripts/package-firefox-zip.mjs',
  'upstreams.json',
];

const EXCLUDED_DIRECTORY_NAMES = new Set([
  '.cache',
  '.codegraph',
  '.git',
  '__MACOSX',
  '_metadata',
  'extension-dev',
  'extension-dist',
  'node_modules',
  'release-dist',
  // Xcode 的本机界面状态，不属于源码。
  'xcuserdata',
]);

const EXCLUDED_FILE_SUFFIXES = ['.crx', '.log', '.map', '.pem', '.tmp', '.zip'];

/** 返回被排除的原因；返回 null 表示这个路径属于源码包。 */
export function sourceExclusionReason(path) {
  const normalized = path.replaceAll('\\', '/').replace(/^\.\/+/, '');
  const existingIssue = releaseArtifactPathIssue(normalized);
  if (existingIssue) return existingIssue;
  const segments = normalized.split('/').filter(Boolean);
  const excludedSegment = segments.find((segment) =>
    EXCLUDED_DIRECTORY_NAMES.has(segment),
  );
  if (excludedSegment) return `依赖或构建产物目录 ${excludedSegment}`;
  const name = segments.at(-1) ?? '';
  if (name === 'Thumbs.db' || name.startsWith('._')) {
    return `系统残留文件 ${name}`;
  }
  const excludedSuffix = EXCLUDED_FILE_SUFFIXES.find((suffix) =>
    name.endsWith(suffix),
  );
  if (excludedSuffix) return `不属于源码的 ${excludedSuffix} 文件`;
  if (name === 'automation.toml') return '本地自动化配置';
  return null;
}

export const SOURCE_SECRET_PATTERNS = [
  ['私钥文件', /-----BEGIN [A-Z ]*PRIVATE KEY-----/],
  ['AWS 访问密钥', /\bAKIA[0-9A-Z]{16}\b/],
  ['GitHub 令牌', /\bgh[pousr]_[A-Za-z0-9]{20,}\b/],
  ['OpenAI 风格密钥', /\bsk-[A-Za-z0-9_-]{24,}\b/],
  ['Google API 密钥', /\bAIza[0-9A-Za-z_-]{24,}\b/],
  ['Slack 令牌', /\bxox[abprs]-[A-Za-z0-9-]{10,}\b/],
];

/** 私钥是硬性红线，其余命中项打印出来供人工确认（测试夹具里会出现假密钥）。 */
export const SOURCE_SECRET_BLOCKERS = new Set(['私钥文件']);

/**
 * 单元测试必须伪造私钥才能证明扫描器有效，这类文件命中时只提示、不阻断。
 */
const SECRET_FIXTURE_PATH = /(?:^|\/)[^/]*\.(?:test|spec)\.(?:mjs|ts|tsx)$/;

/**
 * SponsorBlock 上游内置的 YouTube 客户端公开标识，所有 YouTube 网页端都在用，
 * 不是任何人的账户凭据，因此不计入疑似密钥。
 */
const PUBLIC_UPSTREAM_TOKENS = new Set([
  'AIzaSyA8eiZmM1FaDVjRy-df2KTyQ_vz_yYM39w',
]);

export function sourceSecretFindings(path, contents) {
  const fixture = SECRET_FIXTURE_PATH.test(path.replaceAll('\\', '/'));
  const findings = [];
  for (const [label, pattern] of SOURCE_SECRET_PATTERNS) {
    const match = contents.match(pattern);
    if (!match) continue;
    if (PUBLIC_UPSTREAM_TOKENS.has(match[0])) continue;
    findings.push({
      blocking: !fixture && SOURCE_SECRET_BLOCKERS.has(label),
      fixture,
      label,
      path,
    });
  }
  return findings;
}

/**
 * 源码包没有根目录的 manifest.json，把它当扩展包上传会被商店判为无效；因此在包内放一份
 * 说明，写清哪个文件才是上传用的扩展包。
 */
export const SOURCE_PACKAGE_NOTE = 'SOURCE-PACKAGE-NOTE.txt';

/** 说明正文，会跟着版本号一起变。 */
export function sourcePackageNote(version) {
  const chromiumPackage = `novabay-v${version}-chromium.zip`;
  const edgePackage = `novabay-v${version}-edge.zip`;
  const edgeSlimPackage = `novabay-v${version}-edge-slim.zip`;
  const firefoxPackage = `novabay-v${version}-firefox.zip`;
  return [
    `万象星核 NovaBay v${version} 源码包 / SOURCE CODE PACKAGE`,
    '='.repeat(64),
    '',
    '这是一份源码包，不是扩展包。它没有根目录的 manifest.json，当作扩展上传会被商店拒绝',
    '（Chrome Web Store、Microsoft Edge 加载项与 Firefox 附加组件校验器都会检查清单',
    '的数量与位置）。',
    'This archive is the SOURCE package, not an extension package: it has no root',
    'manifest.json and must not be uploaded as an add-on package.',
    '',
    '上传时该用的文件 / Upload these instead:',
    `  Chrome 商店的扩展包            ->  ${chromiumPackage}`,
    `  Microsoft Edge 加载项的扩展包    ->  ${edgePackage}`,
    `  Edge 加载项的扩展包（首选，体积小）  ->  ${edgeSlimPackage}`,
    `  Firefox AMO 的附加组件文件     ->  ${firefoxPackage}`,
    '  Firefox AMO 的源码栏 / Source  ->  本包 / this archive',
    '',
    '由本包重建扩展包 / Rebuild the shipped packages from this source:',
    '  pnpm install --frozen-lockfile',
    '  pnpm check',
    `  pnpm extension:zip          ->  release-dist/${chromiumPackage}`,
    `  pnpm extension:zip:edge     ->  release-dist/${edgePackage}`,
    `  node scripts/package-edge-zip.mjs --slim  ->  release-dist/${edgeSlimPackage}`,
    `  pnpm extension:zip:firefox  ->  release-dist/${firefoxPackage}`,
    '',
    '环境要求 / Requirements: Windows 10+、macOS 12+ 或主流 Linux；Node.js 22 以上',
    '（本次在 26.10.0 上验证）；pnpm 11.18.0，由 package.json 的 packageManager 字段固定，',
    '用 corepack enable 与 corepack prepare pnpm@11.18.0 --activate 安装。',
    '构建工具的版本清单见 README.md 的《提交 Firefox 源码审核》一节。',
    '',
    'vendor/bilibili/sponsor/upstream-manifest.json 与',
    'vendor/youtube/sponsor/upstream-manifest.json 是 SponsorBlock 上游自带的扩展清单，',
    '内容一字未改，只是从 manifest.json 改名而来：商店校验器不允许产物包里出现第二份',
    'manifest.json，运行时代码从不读取它们。',
    '',
    '许可证 GPL-3.0（见 LICENSE）；第三方组件与来源见 THIRD_PARTY_NOTICES.md 与 upstreams.json。',
    '作者 / Author: XLL Studio · https://blog.medicalstu.cn',
    '原始项目 / Upstream project: https://github.com/LYiHub/Card-master-browser-extension-public',
    '',
  ].join('\n');
}
