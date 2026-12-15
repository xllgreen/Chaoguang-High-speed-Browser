import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import {
  applyEdgeStoreHygiene,
  auditStoreArchive,
  compressedSignatureLabel,
  findCompressedFilesInDirectory,
  formatEdgeHygieneReport,
  formatStoreArchiveAudit,
} from './edge-store-hygiene.mjs';
import { createZipArchiveFromDirectory } from './zip-tree.mjs';

const tempDirs = [];
const extraFiles = [];

async function makeTempDir() {
  const dir = await mkdtemp(join(tmpdir(), 'novabay-hygiene-'));
  tempDirs.push(dir);
  return dir;
}

afterEach(async () => {
  for (const f of extraFiles.splice(0)) {
    await rm(f, { force: true });
  }
  for (const dir of tempDirs.splice(0)) {
    await rm(dir, { recursive: true, force: true });
  }
});

// WOFF2 magic bytes: w O F 2
const WOFF2_MAGIC = Buffer.from([0x77, 0x4f, 0x46, 0x32]);

function fakeWoff2(paddingBytes = 64) {
  return Buffer.concat([WOFF2_MAGIC, Buffer.alloc(paddingBytes, 0xab)]);
}

describe('compressedSignatureLabel', () => {
  it('detects woff2 magic', () => {
    expect(compressedSignatureLabel(fakeWoff2())).toBe('woff2');
  });

  it('detects gzip magic', () => {
    expect(compressedSignatureLabel(Buffer.from([0x1f, 0x8b, 0x08]))).toBe(
      'gzip',
    );
  });

  it('returns null for plain JS', () => {
    expect(compressedSignatureLabel(Buffer.from('var x = 1'))).toBeNull();
  });

  it('returns null for short buffer', () => {
    expect(compressedSignatureLabel(Buffer.from([0x77]))).toBeNull();
  });
});

describe('findCompressedFilesInDirectory', () => {
  it('finds woff2 files in nested directories', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'icon.woff2'), fakeWoff2());
    await writeFile(join(dir, 'fonts', 'normal.txt'), Buffer.from('plain'));
    const result = await findCompressedFilesInDirectory(dir);
    expect(result).toHaveLength(1);
    expect(result[0].path).toBe('fonts/icon.woff2');
    expect(result[0].signature).toBe('woff2');
  });

  it('returns empty array for clean directory', async () => {
    const dir = await makeTempDir();
    await writeFile(join(dir, 'index.js'), 'console.log(1)');
    const result = await findCompressedFilesInDirectory(dir);
    expect(result).toEqual([]);
  });
});

describe('applyEdgeStoreHygiene', () => {
  it('inlines woff2 into CSS url() and preserves format()', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    const fontBytes = fakeWoff2(128);
    await writeFile(join(dir, 'fonts', 'remixicon.woff2'), fontBytes);
    await writeFile(
      join(dir, 'remixicon.css'),
      '@font-face {\n  font-family: RemixIcon;\n  src: url("fonts/remixicon.woff2") format("woff2"), local("RemixIcon");\n}',
    );
    const report = await applyEdgeStoreHygiene(dir);
    expect(report.inlined).toHaveLength(1);
    expect(report.inlined[0].font).toBe('fonts/remixicon.woff2');
    expect(report.removedFonts).toContain('fonts/remixicon.woff2');
    const newCss = await readFile(join(dir, 'remixicon.css'), 'utf8');
    expect(newCss).toContain('data:font/woff2;base64,');
    expect(newCss).toContain('format("woff2")');
    const remaining = await findCompressedFilesInDirectory(dir);
    expect(remaining).toHaveLength(0);
  });

  it('removes references to missing woff2 including their format()', async () => {
    const dir = await makeTempDir();
    // Need at least one real woff2 so inlineCssFontReferences runs at all
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'present.woff2'), fakeWoff2(64));
    await writeFile(
      join(dir, 'style.css'),
      '@font-face { src: url(fonts/present.woff2) format("woff2"); }',
    );
    await writeFile(
      join(dir, 'upstream.css'),
      '@font-face {\n  src: local("X"), url("missing.woff2") format("woff2");\n}',
    );
    const report = await applyEdgeStoreHygiene(dir);
    expect(
      report.droppedReferences.some((r) => r.font.includes('missing.woff2')),
    ).toBe(true);
    const newCss = await readFile(join(dir, 'upstream.css'), 'utf8');
    expect(newCss).not.toContain('missing.woff2');
  });

  it('returns clean report when directory has no compressed files', async () => {
    const dir = await makeTempDir();
    await writeFile(join(dir, 'app.css'), '.btn { color: red; }');
    const report = await applyEdgeStoreHygiene(dir);
    expect(report.inlined).toHaveLength(0);
    expect(report.droppedReferences).toHaveLength(0);
    expect(report.neutralizedScripts).toHaveLength(0);
    expect(report.removedFonts).toHaveLength(0);
  });

  it('is idempotent — second run reports no changes', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'f.woff2'), fakeWoff2(64));
    await writeFile(
      join(dir, 'x.css'),
      '@font-face { src: url(fonts/f.woff2) format("woff2"); }',
    );
    await applyEdgeStoreHygiene(dir);
    const report2 = await applyEdgeStoreHygiene(dir);
    expect(report2.inlined).toHaveLength(0);
    expect(report2.droppedReferences).toHaveLength(0);
    expect(report2.removedFonts).toHaveLength(0);
  });

  it('deactivates small preload script that references deleted font', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'icon.woff2'), fakeWoff2(64));
    await writeFile(
      join(dir, 'icons.css'),
      '@font-face { src: url(fonts/icon.woff2) format("woff2"); }',
    );
    await writeFile(
      join(dir, 'preload.js'),
      'fetch("fonts/icon.woff2").then(r=>r.blob());',
    );
    const report = await applyEdgeStoreHygiene(dir);
    expect(report.neutralizedScripts).toHaveLength(1);
    expect(report.neutralizedScripts[0]).toContain('preload.js');
    const after = await readFile(join(dir, 'preload.js'), 'utf8');
    expect(after).toContain('(function () {}');
  });

  it('strips woff2 entries from manifest web_accessible_resources', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'a.woff2'), fakeWoff2(64));
    await writeFile(
      join(dir, 'style.css'),
      '@font-face { src: url(fonts/a.woff2) format("woff2"); }',
    );
    await writeFile(
      join(dir, 'manifest.json'),
      JSON.stringify({
        web_accessible_resources: [
          { resources: ['fonts/a.woff2', 'other.js'], matches: ['<all_urls>'] },
        ],
      }),
    );
    await applyEdgeStoreHygiene(dir);
    const updated = JSON.parse(
      await readFile(join(dir, 'manifest.json'), 'utf8'),
    );
    const resources = updated.web_accessible_resources[0].resources;
    expect(resources).not.toContain('fonts/a.woff2');
    expect(resources).toContain('other.js');
  });

  it('throws when non-woff2 compressed files remain', async () => {
    const dir = await makeTempDir();
    // Place a gzip file and also a woff2 (so the function enters the processing path)
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'real.woff2'), fakeWoff2(64));
    await writeFile(
      join(dir, 'f.css'),
      '@font-face { src: url(fonts/real.woff2) format("woff2"); }',
    );
    await writeFile(
      join(dir, 'payload.gz'),
      Buffer.from([0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00]),
    );
    let err;
    try {
      await applyEdgeStoreHygiene(dir);
    } catch (e) {
      err = e;
    }
    expect(err).toBeDefined();
    expect(err.message).toContain('压缩');
  });

  it('reports gzip files when no woff2 present (caught in otherCompressedFiles field)', async () => {
    const dir = await makeTempDir();
    await writeFile(
      join(dir, 'only.gz'),
      Buffer.from([0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00]),
    );
    const report = await applyEdgeStoreHygiene(dir);
    expect(report.otherCompressedFiles).toHaveLength(1);
    expect(report.otherCompressedFiles[0].path).toBe('only.gz');
  });
});

describe('auditStoreArchive', () => {
  it('detects woff2 inside a zip', async () => {
    const srcDir = await makeTempDir();
    await mkdir(join(srcDir, 'fonts'), { recursive: true });
    await writeFile(join(srcDir, 'fonts', 'icon.woff2'), fakeWoff2(64));
    await writeFile(join(srcDir, 'style.css'), '.a{color:red}');
    const zipPath = join(srcDir, '..', 'test-detect.zip');
    extraFiles.push(zipPath);
    await createZipArchiveFromDirectory(srcDir, zipPath);
    const audit = await auditStoreArchive(zipPath);
    expect(
      audit.compressedEntries.some((e) => e.name === 'fonts/icon.woff2'),
    ).toBe(true);
  });

  it('clean zip has zero compressed entries', async () => {
    const srcDir = await makeTempDir();
    await writeFile(join(srcDir, 'manifest.json'), '{"name":"x"}');
    await writeFile(join(srcDir, 'app.js'), 'var x=1');
    const zipPath = join(srcDir, '..', 'test-clean.zip');
    extraFiles.push(zipPath);
    await createZipArchiveFromDirectory(srcDir, zipPath);
    const audit = await auditStoreArchive(zipPath);
    expect(audit.compressedEntries).toHaveLength(0);
    expect(audit.manifestEntries).toEqual(['manifest.json']);
  });

  it('counts manifest.json entries correctly', async () => {
    const srcDir = await makeTempDir();
    await writeFile(join(srcDir, 'manifest.json'), '{}');
    await mkdir(join(srcDir, 'vendor/ext'), { recursive: true });
    await writeFile(join(srcDir, 'vendor/ext/manifest.json'), '{}');
    const zipPath = join(srcDir, '..', 'test-two-manifests.zip');
    extraFiles.push(zipPath);
    await createZipArchiveFromDirectory(srcDir, zipPath);
    const audit = await auditStoreArchive(zipPath);
    expect(audit.manifestEntries).toHaveLength(2);
  });
});

describe('formatEdgeHygieneReport', () => {
  it('renders report lines for a processed directory', async () => {
    const dir = await makeTempDir();
    await mkdir(join(dir, 'fonts'), { recursive: true });
    await writeFile(join(dir, 'fonts', 'x.woff2'), fakeWoff2(128));
    await writeFile(
      join(dir, 'f.css'),
      '@font-face{src:url(fonts/x.woff2) format("woff2")}',
    );
    const report = await applyEdgeStoreHygiene(dir);
    const text = formatEdgeHygieneReport(report);
    expect(text).toContain('内联');
    expect(text).toContain('x.woff2');
  });

  it('reports no changes for already-clean directory', async () => {
    const dir = await makeTempDir();
    await writeFile(join(dir, 'app.js'), 'x');
    const report = await applyEdgeStoreHygiene(dir);
    const text = formatEdgeHygieneReport(report);
    expect(text).toContain('本来就没有压缩文件');
  });
});

describe('formatStoreArchiveAudit', () => {
  it('renders summary with file count and compressed count', async () => {
    const srcDir = await makeTempDir();
    await writeFile(join(srcDir, 'a.js'), 'x');
    await writeFile(join(srcDir, 'b.woff2'), fakeWoff2(64));
    const zipPath = join(srcDir, '..', 'test-audit-fmt.zip');
    extraFiles.push(zipPath);
    await createZipArchiveFromDirectory(srcDir, zipPath);
    const audit = await auditStoreArchive(zipPath);
    const text = formatStoreArchiveAudit(audit);
    expect(text).toContain('manifest.json 数量：0');
    expect(text).toContain('包内压缩文件：1 个');
  });
});
