import { describe, expect, it } from 'vitest';

import {
  assembleFirefoxFilterAsset,
  firefoxFilterAssetPartPaths,
  isFirefoxFilterAssetIndex,
} from './firefox-filter-asset';

const directory = 'filters/webrequest';
const index = (count: number) => ({
  filterId: 2,
  parts: Array.from(
    { length: count },
    (_unused, position) => `filter_2_part_${position + 1}.json`,
  ),
});
const part = (position: number, content: string) => ({
  filterId: 2,
  index: position,
  content,
});

describe('Firefox chunked filter assets', () => {
  it('recognises an index file instead of a plain asset', () => {
    expect(isFirefoxFilterAssetIndex({ filterId: 2, parts: ['a.json'] })).toBe(
      true,
    );
    expect(isFirefoxFilterAssetIndex({ filterId: 2, content: '||ads^' })).toBe(
      false,
    );
    expect(isFirefoxFilterAssetIndex({ filterId: 2, parts: [] })).toBe(false);
    expect(isFirefoxFilterAssetIndex(null)).toBe(false);
    expect(isFirefoxFilterAssetIndex(undefined)).toBe(false);
    expect(isFirefoxFilterAssetIndex({ parts: ['a.json'] })).toBe(false);
  });

  it('keeps part files inside the asset directory', () => {
    expect(firefoxFilterAssetPartPaths(directory, index(2))).toEqual([
      'filters/webrequest/filter_2_part_1.json',
      'filters/webrequest/filter_2_part_2.json',
    ]);
    for (const name of ['../filter_2_part_1.json', 'a/b.json', 'parts.txt']) {
      expect(() =>
        firefoxFilterAssetPartPaths(directory, { filterId: 2, parts: [name] }),
      ).toThrow();
    }
  });

  it('reassembles parts in manifest order', () => {
    const asset = assembleFirefoxFilterAsset(index(4), [
      part(1, '||one.example^\n'),
      part(2, '||two.example^\n'),
      part(3, '||three.example^\n'),
      part(4, '||four.example^'),
    ]);
    expect(asset).toEqual({
      filterId: 2,
      content:
        '||one.example^\n||two.example^\n||three.example^\n||four.example^',
    });
    expect(asset.content.split('\n')).toHaveLength(4);
  });

  it('carries conversion data from the manifest', () => {
    const conversionData = {
      originals: ['||one.example^'],
      conversions: { 1: 2 },
    };
    const asset = assembleFirefoxFilterAsset({ ...index(2), conversionData }, [
      part(1, '||one.example^\n'),
      part(2, '||one.example^'),
    ]);
    expect(asset.conversionData).toEqual(conversionData);
  });

  it('rejects manifests and parts that disagree', () => {
    expect(() =>
      assembleFirefoxFilterAsset(index(3), [part(1, 'a\n')]),
    ).toThrow(/分片数量不符/);
    expect(() =>
      assembleFirefoxFilterAsset(index(2), [
        { ...part(2, 'a\n'), filterId: 3 },
        part(1, 'b'),
      ]),
    ).toThrow(/第 1 个分片无效/);
    expect(() =>
      assembleFirefoxFilterAsset(index(2), [part(1, '   \n'), part(2, '  ')]),
    ).toThrow(/分片内容为空/);
  });
});
