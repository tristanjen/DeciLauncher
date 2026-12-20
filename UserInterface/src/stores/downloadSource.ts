// 下载源偏好（下载页与设置页共享，localStorage 持久化）
// mirror           = 优先使用 BMCLAPI 镜像源（默认）
// official-first   = 优先使用官方源，在加载缓慢时换用镜像源
// official         = 尽量使用官方源
import { ref, watch } from 'vue'
// localStorage 安全读写（WebView2 存储不可用时降级内存态）
import { safeGet, safeSet } from './storage'

export type DownloadSource = 'mirror' | 'official-first' | 'official'

const DEFAULT_SOURCE: DownloadSource = 'mirror'

function isDownloadSource(value: string | null): value is DownloadSource {
  return value === 'mirror' || value === 'official-first' || value === 'official'
}

function loadSource(): DownloadSource {
  const stored = safeGet('download-source')
  return isDownloadSource(stored) ? stored : DEFAULT_SOURCE
}

// 当前下载源偏好（localStorage 持久化）
export const downloadSource = ref<DownloadSource>(loadSource())

watch(downloadSource, (v) => safeSet('download-source', v))
