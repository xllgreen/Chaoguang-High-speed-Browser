import { describe, expect, it } from 'vitest';

import {
  REQUIRED_SOURCE_ENTRIES,
  SOURCE_DIRECTORIES,
  SOURCE_PACKAGE_NOTE,
  sourceExclusionReason,
  sourcePackageNote,
  sourceSecretFindings,
} from './source-artifact-rules.mjs';

describe('源码包文件清单', () => {
  it('排除依赖、构建产物与私钥', () => {
    for (const path of [
      'node_modules/vite/index.js',
      'extension-dist/firefox/background.js',
      'extension-dev/manifest.json',
      'release-dist/novabay-v0.0.1-firefox.zip',
      'src/index.ts.map',
      'src/tmp-draft.mjs.tmp',
      'vendor/bilibili/sponsor/_metadata/verified_contents.json',
      'assets/.DS_Store',
      'extension/novabay.pem',
      'extension/novabay.crx',
      'safari/Card Master.xcodeproj/xcuserdata/bingo.xcuserdatad/UserInterfaceState.xcuserstate',
    ]) {
      expect(sourceExclusionReason(path), path).not.toBeNull();
    }
  });

  it('保留重建扩展需要的源码目录', () => {
    for (const path of [
      'src/hosts/extension/manifest.test.ts',
      'extension/manifest.firefox.json',
      'scripts/package-extension.mjs',
      'scripts/source-artifact-rules.mjs',
      'vendor/youtube/sponsor/js/background.js',
      'assets/userscript-deck/visual/action-icons/novabay-icon.svg',
      '.github/workflows/ci.yml',
      'safari/project.yml',
    ]) {
      expect(sourceExclusionReason(path), path).toBeNull();
    }
  });

  it('列出可重建的最小必需文件，且都在源码目录内', () => {
    expect(REQUIRED_SOURCE_ENTRIES.length).toBeGreaterThan(0);
    for (const entry of REQUIRED_SOURCE_ENTRIES) {
      const top = entry.split('/')[0];
      expect(SOURCE_DIRECTORIES.includes(top) || entry === top, entry).toBe(
        true,
      );
    }
  });
});

describe('源码包密钥扫描', () => {
  it('私钥命中即阻断', () => {
    const findings = sourceSecretFindings(
      'extension/leak.pem',
      '-----BEGIN PRIVATE KEY-----\nabcdef\n-----END PRIVATE KEY-----\n',
    );
    expect(findings.length).toBe(1);
    expect(findings[0]?.blocking).toBe(true);
  });

  it('普通接口地址不算密钥', () => {
    expect(
      sourceSecretFindings(
        'src/ai/domain/model-catalog.ts',
        'https://api.openai.com/v1/chat/completions',
      ),
    ).toEqual([]);
  });

  it('测试夹具里的伪造私钥只提示不阻断', () => {
    const fixture = sourceSecretFindings(
      'scripts/self-check.test.mjs',
      '-----BEGIN RSA PRIVATE KEY-----\nfake\n',
    );
    expect(fixture.length).toBe(1);
    expect(fixture[0]?.fixture).toBe(true);
    expect(fixture[0]?.blocking).toBe(false);
    const leaked = sourceSecretFindings(
      'src/settings.ts',
      '-----BEGIN RSA PRIVATE KEY-----\nreal\n',
    );
    expect(leaked[0]?.fixture).toBe(false);
    expect(leaked[0]?.blocking).toBe(true);
  });

  it('公开的上游客户端标识不算密钥', () => {
    expect(
      sourceSecretFindings(
        'vendor/youtube/sponsor/js/content.js',
        'https://www.youtube.com/youtubei/v1/player?key=AIzaSyA8eiZmM1FaDVjRy-df2KTyQ_vz_yYM39w',
      ),
    ).toEqual([]);
    expect(
      sourceSecretFindings('src/config.ts', 'AIzaSyaaaaaaaaaaaaaaaaaaaaaaaa1'),
    ).toHaveLength(1);
  });
});

describe('源码包上传说明', () => {
  it('说明写清该上传哪个包，并跟随版本号', () => {
    const note = sourcePackageNote('9.9.9');
    expect(note).toContain('novabay-v9.9.9-chromium.zip');
    expect(note).toContain('novabay-v9.9.9-edge.zip');
    expect(note).toContain('novabay-v9.9.9-firefox.zip');
    expect(note).toContain('pnpm extension:zip:edge');
    expect(note).toContain('pnpm extension:zip:firefox');
    expect(note).toContain('upstream-manifest.json');
    expect(note).toContain('XLL Studio');
    expect(sourcePackageNote('0.0.1')).not.toContain('9.9.9');
  });

  it('说明文件本身会被收进源码包', () => {
    expect(SOURCE_PACKAGE_NOTE).toBe('SOURCE-PACKAGE-NOTE.txt');
    expect(sourceExclusionReason(SOURCE_PACKAGE_NOTE)).toBeNull();
  });
});
