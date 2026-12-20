// 下载页使用的展示格式化工具（纯函数，不依赖 store 状态）。

const BYTE_UNITS = ['B', 'KB', 'MB', 'GB', 'TB'] as const

/** 将字节数格式化为带单位的可读文本（按 1024 进位，单位符号保持通用）。 */
export function formatBytes(bytes: number, locale: string): string {
  const safe = Number.isFinite(bytes) && bytes > 0 ? bytes : 0
  let value = safe
  let unit = 0
  while (value >= 1024 && unit < BYTE_UNITS.length - 1) {
    value /= 1024
    unit += 1
  }
  const digits = unit === 0 ? 0 : value >= 100 ? 0 : value >= 10 ? 1 : 2
  const formatted = new Intl.NumberFormat(locale, { maximumFractionDigits: digits }).format(value)
  return `${formatted} ${BYTE_UNITS[unit]}`
}

/** 版本发布日期：非法或缺失的日期原样显示，避免出现 Invalid Date。 */
export function formatReleaseDate(value: string, locale: string): string {
  if (!value) return ''
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  try {
    return new Intl.DateTimeFormat(locale, { year: 'numeric', month: 'short', day: 'numeric' }).format(date)
  } catch {
    return value
  }
}

/**
 * 将游戏目录归一化为可比较的路径：统一分隔符、去掉多余斜杠与尾部分隔符；
 * Windows 盘符/UNC 路径忽略大小写，POSIX 路径保留大小写。空串归一化为 ''。
 */
export function normalizeGamePathForComparison(value: string): string {
  const trimmed = value.trim()
  if (trimmed === '') return ''
  const windowsStyle =
    trimmed.startsWith('\\\\') ||
    trimmed.startsWith('//') ||
    (trimmed.length >= 2 && trimmed[1] === ':')
  let normalized = trimmed.replaceAll('\\', '/')
  while (normalized.includes('//')) normalized = normalized.replaceAll('//', '/')
  const isDriveRoot = normalized.length === 3 && normalized[1] === ':' && normalized[2] === '/'
  if (normalized.length > 1 && normalized.endsWith('/') && !isDriveRoot) {
    normalized = normalized.slice(0, -1)
  }
  return windowsStyle ? normalized.toLowerCase() : normalized
}

/** 比较两段游戏目录路径是否指向同一位置（尾部分隔符、斜杠方向和 Windows 盘符大小写不敏感）。 */
export function isSameGameDirectory(first: string, second: string): boolean {
  const normalized = normalizeGamePathForComparison(first)
  return normalized !== '' && normalized === normalizeGamePathForComparison(second)
}
