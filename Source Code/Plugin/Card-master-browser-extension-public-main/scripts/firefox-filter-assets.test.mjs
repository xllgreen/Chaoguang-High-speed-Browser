import { Buffer } from 'node:buffer';
import { describe, expect, it } from 'vitest';

import {
  buildFirefoxFilterAssetFiles,
  firefoxFilterAssetMaxBytes,
  firefoxFilterAssetName,
  firefoxFilterPartName,
  firefoxLinterParseLimitBytes,
} from './firefox-filter-assets.mjs';

function repeatLines(count, line) {
  return Array.from({ length: count }, (_unused, index) =>
    line.replace('#', String(index)),
  ).join('\n');
}

function reassemble(files) {
  const index = JSON.parse(files[0].text);
  if (!Array.isArray(index.parts)) return index.content;
  expect(files.slice(1)).toHaveLength(index.parts.length);
  index.parts.forEach((partName, position) => {
    expect(files[position + 1].name).toBe(partName);
  });
  return index.parts
    .map((_partName, position) => {
      const part = JSON.parse(files[position + 1].text);
      expect(part.index).toBe(position + 1);
      expect(part.filterId).toBe(index.filterId);
      return part.content;
    })
    .join('');
}

describe('Firefox filter asset splitter', () => {
  it('keeps the parse limit and per-file budget consistent', () => {
    expect(firefoxLinterParseLimitBytes).toBe(5_000_000);
    expect(firefoxFilterAssetMaxBytes).toBeLessThan(
      firefoxLinterParseLimitBytes,
    );
    expect(firefoxFilterAssetName(2)).toBe('filter_2.json');
    expect(firefoxFilterPartName(2, 3)).toBe('filter_2_part_3.json');
  });

  it('writes one file when the asset already fits', () => {
    const asset = { filterId: 9, content: '||ads.example^\n##.banner' };
    const { files, partCount } = buildFirefoxFilterAssetFiles(asset);
    expect(partCount).toBe(1);
    expect(files).toHaveLength(1);
    expect(files[0].name).toBe('filter_9.json');
    expect(JSON.parse(files[0].text)).toEqual(asset);
  });

  it('splits oversized assets into ordered parts that restore the source', () => {
    const content = repeatLines(
      40_000,
      '||tracker-#.example^/$document,~||allow.example^',
    );
    const { files, partCount } = buildFirefoxFilterAssetFiles(
      { filterId: 2, content },
      100_000,
    );
    expect(partCount).toBeGreaterThan(2);
    expect(files).toHaveLength(partCount + 1);
    expect(files[0].name).toBe('filter_2.json');
    expect(reassemble(files)).toBe(content);
    for (const file of files) {
      expect(Buffer.byteLength(file.text, 'utf8')).toBeLessThanOrEqual(100_000);
    }
    const index = JSON.parse(files[0].text);
    expect(Object.keys(index).sort()).toEqual(['filterId', 'parts']);
    expect(Object.keys(JSON.parse(files[1].text)).sort().join(',')).toBe(
      'content,filterId,index',
    );
  });

  it('splits on line boundaries so parts stay readable', () => {
    const content = repeatLines(6_000, 'example-#.com##[data-ad]');
    const { files } = buildFirefoxFilterAssetFiles(
      { filterId: 3, content },
      40_000,
    );
    for (const file of files.slice(1)) {
      const part = JSON.parse(file.text);
      if (part.index < files.length - 1) {
        expect(part.content.endsWith('\n')).toBe(true);
      }
    }
    expect(reassemble(files)).toBe(content);
  });

  it('handles text without newlines and heavy escaping', () => {
    const content = [
      '"quoted"'.repeat(40),
      'back\\slash'.repeat(40),
      '\u0001\u001f control chars'.repeat(40),
      '中文规则与 emoji \u{1F9E0}\u{1FAE7}'.repeat(2_000),
    ].join('');
    const { files } = buildFirefoxFilterAssetFiles(
      { filterId: 18, content },
      20_000,
    );
    expect(files.length).toBeGreaterThan(3);
    expect(reassemble(files)).toBe(content);
  });

  it('keeps conversion data on the index file', () => {
    const conversionData = { originals: ['a', 'b'], conversions: { 1: 2 } };
    const { files } = buildFirefoxFilterAssetFiles(
      {
        filterId: 4,
        content: repeatLines(20_000, '||#.example^'),
        conversionData,
      },
      80_000,
    );
    const index = JSON.parse(files[0].text);
    expect(index.conversionData).toEqual(conversionData);
    expect(JSON.parse(files[1].text).conversionData).toBeUndefined();
  });

  it('rejects unusable assets and budgets', () => {
    expect(() => buildFirefoxFilterAssetFiles({ filterId: 1 })).toThrow();
    expect(() =>
      buildFirefoxFilterAssetFiles({ filterId: 1, content: '   ' }),
    ).toThrow();
    expect(() =>
      buildFirefoxFilterAssetFiles({ filterId: 1.5, content: 'x' }),
    ).toThrow();
    expect(() =>
      buildFirefoxFilterAssetFiles(
        { filterId: 1, content: repeatLines(500, '||#.example^') },
        2_000,
      ),
    ).toThrow();
  });
});
