import type { FirefoxFilterAsset } from './adguard-firefox-configuration';

/**
 * 内置过滤规则体积可能超过 Firefox 校验器的 5 MB 解析上限，因此打包时把超预算的
 * 规则文本拆成同一目录下的多个分片：`filter_<id>.json` 退化为分片清单，
 * `filter_<id>_part_<n>.json` 按顺序保存文本片段，读取时原样拼接即可还原。
 */
export type FirefoxFilterAssetIndex = {
  filterId: number;
  parts: string[];
  conversionData?: FirefoxFilterAsset['conversionData'];
};

export type FirefoxFilterAssetPart = {
  filterId: number;
  index: number;
  content: string;
};

const PART_NAME_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]*\.json$/;

export function isFirefoxFilterAssetIndex(
  value: unknown,
): value is FirefoxFilterAssetIndex {
  if (typeof value !== 'object' || value === null) return false;
  const candidate = value as Partial<FirefoxFilterAssetIndex>;
  return (
    typeof candidate.filterId === 'number' &&
    Array.isArray(candidate.parts) &&
    candidate.parts.length > 0 &&
    candidate.parts.every(
      (name) => typeof name === 'string' && name.length > 0,
    ) &&
    typeof (value as Partial<FirefoxFilterAsset>).content !== 'string'
  );
}

/** 分片只允许和资源清单同目录，文件名不接受路径分隔符或上跳。 */
export function firefoxFilterAssetPartPaths(
  directory: string,
  index: FirefoxFilterAssetIndex,
): string[] {
  return index.parts.map((name) => {
    if (!PART_NAME_PATTERN.test(name) || name.includes('..')) {
      throw new Error(
        `Firefox 过滤器 ${index.filterId} 的分片文件名不合法：${name}`,
      );
    }
    return `${directory}/${name}`;
  });
}

export function assembleFirefoxFilterAsset(
  index: FirefoxFilterAssetIndex,
  parts: readonly FirefoxFilterAssetPart[],
): FirefoxFilterAsset {
  if (parts.length !== index.parts.length) {
    throw new Error(
      `Firefox 过滤器 ${index.filterId} 的分片数量不符：应为 ${index.parts.length} 个，实际 ${parts.length} 个。`,
    );
  }
  const content = index.parts
    .map((_name, position) => {
      const part = parts[position];
      if (
        !part ||
        part.filterId !== index.filterId ||
        part.index !== position + 1 ||
        typeof part.content !== 'string'
      ) {
        throw new Error(
          `Firefox 过滤器 ${index.filterId} 的第 ${position + 1} 个分片无效。`,
        );
      }
      return part.content;
    })
    .join('');
  if (!content.trim()) {
    throw new Error(`Firefox 过滤器 ${index.filterId} 的分片内容为空。`);
  }
  return {
    filterId: index.filterId,
    content,
    ...(index.conversionData ? { conversionData: index.conversionData } : {}),
  };
}
