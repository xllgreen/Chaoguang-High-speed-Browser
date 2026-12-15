import {
  mkdir,
  mkdtemp,
  readdir,
  readFile,
  rm,
  writeFile,
} from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it } from 'vitest';

import {
  applyEdgeSlimProfile,
  copyExtensionTree,
  EDGE_SLIM_MAX_ZIP_BYTES,
  EDGE_SLIM_REMOVED_FILTER_IDS,
  formatEdgeSlimReport,
  pruneInlinedFilterCatalog,
} from './edge-slim-profile.mjs';

const projectRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');

const tempDirs = [];

async function makeTempDir() {
  const dir = await mkdtemp(join(tmpdir(), 'novabay-slim-'));
  tempDirs.push(dir);
  return dir;
}

afterEach(async () => {
  for (const dir of tempDirs.splice(0)) {
    await rm(dir, { force: true, recursive: true });
  }
});

const catalog = [
  {
    defaultEnabled: false,
    description: 'EasyList 与 AdGuard 英文广告规则',
    filterId: 2,
    group: 'ads',
    id: 'adguard-base',
    name: 'AdGuard 基础过滤器',
    ruleCount: 75777,
  },
  {
    defaultEnabled: true,
    description: '移除链接中的常见跟踪参数',
    filterId: 17,
    group: 'privacy',
    id: 'adguard-url-tracking',
    name: 'AdGuard URL 跟踪保护',
    ruleCount: 2403,
  },
  {
    defaultEnabled: false,
    description: '点赞、分享与社交小部件',
    filterId: 4,
    group: 'social',
    id: 'adguard-social',
    name: 'AdGuard 社交媒体过滤器',
    ruleCount: 630,
  },
];

const prettyBundle = [
  '//#region src/content-blocking/domain/filter-catalog.json',
  'var catalog = [',
  '\t{',
  '\t\tid: "adguard-base",',
  '\t\tfilterId: 2,',
  '\t\tname: "AdGuard 基础过滤器",',
  '\t\tdescription: "EasyList 与 AdGuard 英文广告规则",',
  '\t\tgroup: "ads",',
  '\t\tdefaultEnabled: !1,',
  '\t\truleCount: 75777',
  '\t},',
  '\t{',
  '\t\tid: "adguard-url-tracking",',
  '\t\tfilterId: 17,',
  '\t\tname: "AdGuard URL 跟踪保护",',
  '\t\tdescription: "移除链接中的常见跟踪参数",',
  '\t\tgroup: "privacy",',
  '\t\tdefaultEnabled: !0,',
  '\t\truleCount: 2403',
  '\t},',
  '];',
  '//#endregion',
  'const total = catalog.length;',
  '',
].join('\n');

// 压缩产物：字符串里同时带逗号与方括号，剪枝时不能被它们带偏。
const minifiedBundle =
  'var Fe=[{id:"adguard-base",filterId:2,name:"AdGuard 基础过滤器",description:"a,b [x]",group:"ads",defaultEnabled:!1,ruleCount:75777},' +
  '{id:"adguard-url-tracking",filterId:17,name:"跟踪",description:"保留,逗号",group:"privacy",defaultEnabled:!0,ruleCount:2403}];' +
  'const n=Fe.length;\n';

const threeEntryBundle =
  'var Fe=[{id:"adguard-base",filterId:2,defaultEnabled:!1},' +
  '{id:"adguard-url-tracking",filterId:17,defaultEnabled:!0},' +
  '{id:"adguard-social",filterId:4,defaultEnabled:!1}];const n=Fe.length;';

async function writeFixtureFile(directory, relativePath, contents) {
  const target = join(directory, ...relativePath.split('/'));
  await mkdir(dirname(target), { recursive: true });
  await writeFile(target, contents);
  return target;
}

async function makeExtensionFixture(options = {}) {
  const dir = await makeTempDir();
  const ruleResources = [
    {
      enabled: true,
      id: 'ruleset_17',
      path: 'filters/declarative/ruleset_17/ruleset_17.json',
    },
    {
      enabled: false,
      id: 'ruleset_2',
      path: 'filters/declarative/ruleset_2/ruleset_2.json',
    },
  ];
  if (options.rulePathOutsideOwnDirectory) {
    ruleResources[1].path = 'filters/declarative/shared/ruleset_2.json';
  }
  if (options.enabledRulesetIsRemoved) {
    ruleResources[1].enabled = true;
  }
  if (options.missingEnabledRulesetFile) {
    ruleResources[0].path = 'filters/declarative/ruleset_17/absent.json';
  }
  await writeFixtureFile(
    dir,
    'manifest.json',
    `${JSON.stringify(
      {
        declarative_net_request: { rule_resources: ruleResources },
        name: '万象星核 NovaBay',
        version: '0.0.1',
      },
      null,
      2,
    )}\n`,
  );
  await writeFixtureFile(
    dir,
    'filters/declarative/ruleset_17/ruleset_17.json',
    JSON.stringify([{ id: 1 }, { id: 2 }]),
  );
  await writeFixtureFile(
    dir,
    'filters/declarative/ruleset_2/ruleset_2.json',
    JSON.stringify([{ id: 1 }, { id: 2 }, { id: 3 }]),
  );
  await writeFixtureFile(
    dir,
    'project-assets/userscript-deck/audio/card/deal-04.mp3',
    'fake-audio',
  );
  await writeFixtureFile(
    dir,
    'project-assets/userscript-deck/visual/content-blocking-vfx/sword-slash-02.webm',
    'fake-video',
  );
  await writeFixtureFile(
    dir,
    'project-assets/userscript-deck/visual/cards/sparkles.gif',
    'keep-me',
  );
  await writeFixtureFile(dir, 'project-assets/img/logo.png', 'keep-me');
  await writeFixtureFile(dir, 'vendor/lumno/wallpapers/a.webp', 'wallpaper');
  await writeFixtureFile(
    dir,
    'vendor/ext/embedded.js',
    'adguard-base 出现在上游代码里，不该动',
  );
  await writeFixtureFile(dir, 'catalog-pretty.js', prettyBundle);
  await writeFixtureFile(dir, 'catalog-minified.js', minifiedBundle);
  return dir;
}

const slimOptions = { filterCatalog: catalog, removedFilterIds: [2] };

describe('pruneInlinedFilterCatalog', () => {
  it('从排版好的目录数组里去掉未启用的过滤器', () => {
    const result = pruneInlinedFilterCatalog(prettyBundle, ['adguard-base']);
    expect(result.arrays).toBe(1);
    expect(result.removed).toEqual(['adguard-base']);
    expect(result.code).not.toContain('adguard-base');
    expect(result.code).toContain('adguard-url-tracking');
    expect(result.code).toContain('const total = catalog.length;');
    new Function(result.code);
  });

  it('压缩过的数组里字符串带逗号与方括号也能剪对', () => {
    const result = pruneInlinedFilterCatalog(minifiedBundle, ['adguard-base']);
    expect(result.arrays).toBe(1);
    expect(result.code).not.toContain('adguard-base');
    expect(result.code).toContain('保留,逗号');
    expect(result.code).toContain('ruleCount:2403');
    new Function(result.code);
  });

  it('字符串里先出现方括号时，仍然能找到真正的数组', () => {
    const result = pruneInlinedFilterCatalog(minifiedBundle, [
      'adguard-url-tracking',
    ]);
    expect(result.arrays).toBe(1);
    expect(result.removed).toEqual(['adguard-url-tracking']);
    expect(result.code).toContain('adguard-base');
    expect(result.code).not.toContain('adguard-url-tracking');
    new Function(result.code);
  });

  it('一次剪掉同一个数组里的多条', () => {
    const result = pruneInlinedFilterCatalog(threeEntryBundle, [
      'adguard-base',
      'adguard-social',
    ]);
    expect(result.arrays).toBe(1);
    expect(result.removed.sort()).toEqual(['adguard-base', 'adguard-social']);
    expect(result.code).toContain('adguard-url-tracking');
    new Function(result.code);
  });

  it('重复执行不会再改动内容', () => {
    const once = pruneInlinedFilterCatalog(prettyBundle, ['adguard-base']);
    const twice = pruneInlinedFilterCatalog(once.code, ['adguard-base']);
    expect(twice.arrays).toBe(0);
    expect(twice.code).toBe(once.code);
  });

  it('不是过滤器目录的数组一律不动', () => {
    const source = 'const tokens = ["adguard-base"];\n';
    const result = pruneInlinedFilterCatalog(source, ['adguard-base']);
    expect(result.arrays).toBe(0);
    expect(result.code).toBe(source);
  });
});

describe('applyEdgeSlimProfile', () => {
  it('删规则集、删清单条目、剪内联目录一次做完', async () => {
    const dir = await makeExtensionFixture();
    const report = await applyEdgeSlimProfile(dir, slimOptions);
    expect(report.removedRulesets).toEqual([
      { id: 'ruleset_2', path: 'filters/declarative/ruleset_2/ruleset_2.json' },
    ]);
    expect(report.removedFilters[0]).toMatchObject({
      catalogId: 'adguard-base',
      name: 'AdGuard 基础过滤器',
      rules: 3,
    });
    const manifest = JSON.parse(
      await readFile(join(dir, 'manifest.json'), 'utf8'),
    );
    expect(manifest.declarative_net_request.rule_resources).toHaveLength(1);
    expect(manifest.declarative_net_request.rule_resources[0].id).toBe(
      'ruleset_17',
    );
    await expect(
      readFile(
        join(dir, 'filters/declarative/ruleset_2/ruleset_2.json'),
        'utf8',
      ),
    ).rejects.toThrow();
    expect(
      await readFile(join(dir, 'catalog-pretty.js'), 'utf8'),
    ).not.toContain('adguard-base');
    expect(
      await readFile(join(dir, 'catalog-minified.js'), 'utf8'),
    ).not.toContain('adguard-base');
    expect(report.removedBytes).toBeGreaterThan(0);
  });

  it('音效与挥砍特效删掉，静态图保留', async () => {
    const dir = await makeExtensionFixture();
    const report = await applyEdgeSlimProfile(dir, slimOptions);
    await expect(
      readFile(
        join(dir, 'project-assets/userscript-deck/audio/card/deal-04.mp3'),
      ),
    ).rejects.toThrow();
    await expect(
      readFile(
        join(
          dir,
          'project-assets/userscript-deck/visual/content-blocking-vfx/sword-slash-02.webm',
        ),
      ),
    ).rejects.toThrow();
    expect(
      await readFile(
        join(dir, 'project-assets/userscript-deck/visual/cards/sparkles.gif'),
      ),
    ).toBeTruthy();
    expect(
      await readFile(join(dir, 'project-assets/img/logo.png')),
    ).toBeTruthy();
    expect(report.mediaBytes).toBeGreaterThan(0);
  });

  it('上游 vendor 代码一律不碰', async () => {
    const dir = await makeExtensionFixture();
    await applyEdgeSlimProfile(dir, slimOptions);
    expect(
      await readFile(join(dir, 'vendor/ext/embedded.js'), 'utf8'),
    ).toContain('adguard-base');
  });

  it('内置壁纸只有显式要求才删', async () => {
    const kept = await makeExtensionFixture();
    await applyEdgeSlimProfile(kept, slimOptions);
    expect(
      await readFile(join(kept, 'vendor/lumno/wallpapers/a.webp')),
    ).toBeTruthy();
    const dropped = await makeExtensionFixture();
    const report = await applyEdgeSlimProfile(dropped, {
      ...slimOptions,
      builtinWallpapers: true,
    });
    expect(report.wallpapersRemoved).toEqual([
      'vendor/lumno/wallpapers/a.webp',
    ]);
    await expect(
      readFile(join(dropped, 'vendor/lumno/wallpapers/a.webp')),
    ).rejects.toThrow();
  });

  it('重复执行是安全的', async () => {
    const dir = await makeExtensionFixture();
    await applyEdgeSlimProfile(dir, slimOptions);
    const second = await applyEdgeSlimProfile(dir, slimOptions);
    expect(second.removedRulesets).toHaveLength(0);
    expect(second.prunedBundles).toHaveLength(0);
    expect(formatEdgeSlimReport(second)).toContain('已经是瘦身结果');
  });

  it('拒绝删除默认启用的过滤器', async () => {
    const dir = await makeExtensionFixture({ enabledRulesetIsRemoved: true });
    await expect(applyEdgeSlimProfile(dir, slimOptions)).rejects.toThrow(
      '默认启用',
    );
  });

  it('拒绝猜测规则文件所在的目录', async () => {
    const dir = await makeExtensionFixture({
      rulePathOutsideOwnDirectory: true,
    });
    await expect(applyEdgeSlimProfile(dir, slimOptions)).rejects.toThrow(
      '拒绝猜测路径',
    );
  });

  it('清单引用了不存在的规则文件时自检失败', async () => {
    const dir = await makeExtensionFixture({
      missingEnabledRulesetFile: true,
    });
    await expect(applyEdgeSlimProfile(dir, slimOptions)).rejects.toThrow(
      '不存在的规则文件',
    );
  });

  it('改写清单时保留原来的缩进与结尾换行', async () => {
    const dir = await makeExtensionFixture();
    await applyEdgeSlimProfile(dir, slimOptions);
    const text = await readFile(join(dir, 'manifest.json'), 'utf8');
    expect(text.startsWith('{\n  "')).toBe(true);
    expect(text.endsWith('}\n')).toBe(true);
  });

  it('剪枝留下的临时解析目录会被清掉', async () => {
    const dir = await makeExtensionFixture();
    await applyEdgeSlimProfile(dir, slimOptions);
    const listing = await readdir(dir);
    expect(
      listing.filter((name) => name.startsWith('.edge-slim-parse-')),
    ).toEqual([]);
  });
});

describe('瘦身档的取舍边界', () => {
  it('只下架默认关闭的过滤器，且留下的启用规则数在浏览器额度内', async () => {
    const realCatalog = JSON.parse(
      await readFile(
        join(projectRoot, 'src/content-blocking/domain/filter-catalog.json'),
        'utf8',
      ),
    );
    const byFilterId = new Map(
      realCatalog.map((filter) => [filter.filterId, filter]),
    );
    for (const filterId of EDGE_SLIM_REMOVED_FILTER_IDS) {
      const filter = byFilterId.get(filterId);
      expect(filter, String(filterId)).toBeDefined();
      expect(filter.defaultEnabled, filter.id).toBe(false);
    }
    const enabledRuleCount = realCatalog
      .filter((filter) => filter.defaultEnabled)
      .reduce((total, filter) => total + filter.ruleCount, 0);
    expect(enabledRuleCount).toBeLessThanOrEqual(30000);
    expect(EDGE_SLIM_MAX_ZIP_BYTES).toBeGreaterThan(0);
    expect(EDGE_SLIM_MAX_ZIP_BYTES).toBeLessThanOrEqual(30000000);
  });
});

describe('copyExtensionTree', () => {
  it('复制出的副本独立，完整包目录一个字节都不动', async () => {
    const source = await makeExtensionFixture();
    const parent = await makeTempDir();
    const destination = join(parent, 'edge-slim');
    await copyExtensionTree(source, destination);
    await writeFile(
      join(destination, 'manifest.json'),
      JSON.stringify({ changed: true }),
    );
    expect(await readFile(join(source, 'manifest.json'), 'utf8')).toContain(
      'NovaBay',
    );
    expect(
      await readFile(join(destination, 'catalog-minified.js'), 'utf8'),
    ).toContain('adguard-base');
  });
});

describe('formatEdgeSlimReport', () => {
  it('把放弃了什么讲清楚', async () => {
    const dir = await makeExtensionFixture();
    const report = await applyEdgeSlimProfile(dir, slimOptions);
    const text = formatEdgeSlimReport(report);
    expect(text).toContain('AdGuard 基础过滤器');
    expect(text).toContain('条规则');
    expect(text).toContain('音效与挥砍特效素材 2 个');
    expect(text).toContain('内联过滤器目录去掉 1 条开关');
    expect(text).toContain('合计释放');
  });
});
