import { Buffer } from 'node:buffer';

/**
 * Firefox 的附加组件校验器只解析 5 MB 以内的代码文件（js / json / css / html），
 * 超出的文件会直接判为 FILE_TOO_LARGE，整包提交失败。这里把这个上限写成常量，
 * 供打包脚本在出包前自检，避免在分发时才发现问题。
 */
export const firefoxLinterParseLimitBytes = 5_000_000;

/**
 * 内置过滤规则是纯数据，但订阅会随版本增长，所以单个资源文件留足余量，
 * 不贴着校验上限走；超预算的规则文本会被拆成同一目录下的多个分片。
 */
export const firefoxFilterAssetMaxBytes = 1_500_000;

export function firefoxFilterAssetName(filterId) {
  return `filter_${filterId}.json`;
}

export function firefoxFilterPartName(filterId, partIndex) {
  return `filter_${filterId}_part_${partIndex}.json`;
}

/**
 * JSON 字符串里每个字符都是独立转义的，因此去掉首尾引号后，
 * 拼接后的字节数等于各片段字节数之和；调用方仍会用硬断言复核。
 */
function escapedStringBytes(text) {
  return Buffer.byteLength(JSON.stringify(text), 'utf8') - 2;
}

function splitOversizedText(text, budgetBytes) {
  const chunks = [];
  let rest = text;
  while (rest.length > 0) {
    let low = 1;
    let high = rest.length;
    let cut = 1;
    while (low <= high) {
      const middle = (low + high) >> 1;
      if (escapedStringBytes(rest.slice(0, middle)) <= budgetBytes) {
        cut = middle;
        low = middle + 1;
      } else {
        high = middle - 1;
      }
    }
    // 不在代理对中间下刀，避免出现孤立码点。
    const previous = rest.charCodeAt(cut - 1);
    if (cut < rest.length && previous >= 0xd800 && previous <= 0xdbff) cut -= 1;
    if (cut < 1) {
      throw new Error('Firefox 过滤器分片预算不足以容纳单个字符。');
    }
    chunks.push(rest.slice(0, cut));
    rest = rest.slice(cut);
  }
  return chunks;
}

/**
 * 把一个 Firefox 过滤规则资源转换成要写进包里的文件列表。
 * 体积不超预算时只有一个文件；超预算时第一个文件是分片清单，其余是分片内容，
 * 分片按行边界切开，运行时按清单顺序直接拼接即可还原原始规则文本。
 */
export function buildFirefoxFilterAssetFiles(
  asset,
  maxBytes = firefoxFilterAssetMaxBytes,
) {
  const { filterId, content, conversionData } = asset ?? {};
  if (!Number.isInteger(filterId) || filterId < 0) {
    throw new Error('Firefox 过滤器资源缺少合法的 filterId。');
  }
  if (typeof content !== 'string' || content.trim().length === 0) {
    throw new Error(`Firefox 过滤器 ${filterId} 的规则文本为空。`);
  }
  if (!Number.isInteger(maxBytes) || maxBytes < 4096) {
    throw new Error('Firefox 过滤器分片预算必须不小于 4096 字节。');
  }

  const assetName = firefoxFilterAssetName(filterId);
  const single = {
    filterId,
    content,
    ...(conversionData ? { conversionData } : {}),
  };
  const singleText = JSON.stringify(single);
  if (Buffer.byteLength(singleText, 'utf8') <= maxBytes) {
    return { files: [{ name: assetName, text: singleText }], partCount: 1 };
  }

  const partOverheadBytes = Buffer.byteLength(
    JSON.stringify({ filterId, index: 9999, content: '' }),
    'utf8',
  );
  const budgetBytes = maxBytes - partOverheadBytes;
  const units = [];
  for (const line of content.split(/(?<=\n)/)) {
    if (line.length === 0) continue;
    if (escapedStringBytes(line) <= budgetBytes) units.push(line);
    else units.push(...splitOversizedText(line, budgetBytes));
  }

  const parts = [];
  let current = '';
  let currentBytes = 0;
  for (const unit of units) {
    const unitBytes = escapedStringBytes(unit);
    if (current && currentBytes + unitBytes > budgetBytes) {
      parts.push(current);
      current = '';
      currentBytes = 0;
    }
    current += unit;
    currentBytes += unitBytes;
  }
  if (current) parts.push(current);

  if (parts.length < 2 || parts.join('') !== content) {
    throw new Error(
      `Firefox 过滤器 ${filterId} 的分片结果无法还原原始规则文本。`,
    );
  }

  const files = parts.map((text, position) => ({
    name: firefoxFilterPartName(filterId, position + 1),
    text: JSON.stringify({
      filterId,
      index: position + 1,
      content: text,
    }),
  }));
  const indexText = JSON.stringify({
    filterId,
    parts: files.map((file) => file.name),
    ...(conversionData ? { conversionData } : {}),
  });
  files.unshift({ name: assetName, text: indexText });

  for (const file of files) {
    const size = Buffer.byteLength(file.text, 'utf8');
    if (size > maxBytes) {
      throw new Error(
        `Firefox 过滤器 ${filterId} 的 ${file.name} 为 ${size} 字节，超出 ${maxBytes} 字节预算。`,
      );
    }
  }
  return { files, partCount: files.length - 1 };
}
