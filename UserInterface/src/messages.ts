// 前端 ↔ 后端消息协议类型契约。
// 与 C# 后端序列化对象（Program.*.cs 中 JsonSerializer.Serialize 的匿名对象）一一对应，
// 修改任一侧消息形状时需同步另一侧。
// 注意：ResponseMap 的 payload 不含 type 字段（native.ts 分发时已剥离）。

import type { JavaEntry } from './stores/java'
import type { GameEntry } from './stores/games'
import type { AccountEntry } from './stores/accounts'
import type { DownloadSource } from './stores/downloadSource'

/** 可下载的 Minecraft 版本条目（来自 list-game-versions 的 versions） */
export interface GameVersionEntry {
  id: string
  /** release / snapshot / old_beta / old_alpha 等；未知类型由 UI 原样显示 */
  type: string
  /** 发布时间（ISO 8601 或后端提供的日期字符串） */
  releaseTime: string
}

/** 下载阶段：metadata=获取元数据，download=下载文件，commit=校验并安装 */
export type GameDownloadPhase = 'metadata' | 'download' | 'commit'

/** 进行中的下载任务进度 */
export interface GameDownloadProgress {
  requestId: number
  jobId: string
  versionId: string
  path: string
  phase: GameDownloadPhase
  completedBytes: number
  totalBytes: number
  filesDone: number
  filesTotal: number
  speedBytesPerSecond: number
}

/** 最近一次已结束下载任务的终态（active 清空后保存） */
export type GameDownloadTerminal =
  | { kind: 'completed'; requestId: number; jobId: string; versionId: string; path: string }
  | {
      kind: 'failed'
      requestId: number
      jobId: string | null
      versionId: string
      path: string
      code: string
      message: string
    }
  | { kind: 'cancelled'; requestId: number; jobId: string; versionId: string; path: string }

/** 版本列表错误（message 已由后端本地化） */
export interface GameVersionListError {
  requestId: number
  code: string
  message: string
}

/** 版本列表响应 */
export interface GameVersionList {
  requestId: number
  source: DownloadSource
  versions: GameVersionEntry[]
  latestRelease: string
  latestSnapshot: string
}

/** 下载开始确认（path 为规范化后的绝对游戏目录） */
export interface GameDownloadStarted {
  requestId: number
  jobId: string
  versionId: string
  path: string
  source: DownloadSource
}

/** 下载完成 */
export interface GameDownloadCompleted {
  requestId: number
  jobId: string
  versionId: string
  path: string
}

/** 下载失败（jobId 为 null 表示 start 在创建任务前即被拒绝） */
export interface GameDownloadFailed {
  requestId: number
  jobId: string | null
  versionId: string
  path: string
  code: string
  message: string
}

/** 下载已取消 */
export interface GameDownloadCancelled {
  requestId: number
  jobId: string
  versionId: string
  path: string
}

/** get-game-download-state 的状态快照 */
export interface GameDownloadState {
  active: GameDownloadProgress | null
  lastTerminal: GameDownloadTerminal | null
}

/** 前端 → 后端请求消息 */
export interface RequestMap {
  'set-language': { language: string }
  'set-download-source': { source: DownloadSource }
  'list-game-versions': { requestId: number; source: DownloadSource }
  'start-game-download': { requestId: number; versionId: string; path: string; source: DownloadSource }
  'cancel-game-download': { jobId: string }
  'get-game-download-state': undefined
  'scan-java': { force?: boolean } | undefined
  'scan-games': { path: string }
  'list-accounts': undefined
  'create-offline-account': { name: string }
  'delete-offline-account': { uuid: string }
  'pick-game-path': undefined
  /** 关于页：请求应用信息（后端回发 app-info） */
  'get-app-info': undefined
  'launch-game': {
    gameId: string
    accountUuid: string
    javaPath: string
    maxMemory: number
    minecraftPath: string
  }
  'close-game': undefined
  'cancel-launch': undefined
  'drag-start': undefined
  'drag': { dx: number; dy: number }
  'close': undefined
  'minimize': undefined
}

/** 后端 → 前端响应消息（payload 不含 type 字段） */
export interface ResponseMap {
  'java-list': { javas: JavaEntry[] }
  'java-error': { message: string }
  'game-list': { path: string; games: GameEntry[] }
  'game-path-selected': { path: string }
  'account-list': { accounts: AccountEntry[] }
  'account-error': { message: string }
  /** 应用信息（版本号来自后端程序集，与 csproj Version 一致） */
  'app-info': { version: string }
  'game-error': { message: string }
  'game-launched': undefined
  'game-exited': undefined
  /** 启动阶段进度（stage: parse/java/run/waiting） */
  'launch-progress': { stage: string }
  /** 崩溃分析结果（中文解释，多行） */
  'crash-analysis': { message: string }
  /** 启动警告（如 Java 版本过低，不阻断启动） */
  'launch-warning': { message: string }
  // ---- 游戏下载 ----
  'game-version-list': GameVersionList
  'game-version-list-error': GameVersionListError
  'game-download-started': GameDownloadStarted
  'game-download-progress': GameDownloadProgress
  'game-download-completed': GameDownloadCompleted
  'game-download-failed': GameDownloadFailed
  'game-download-cancelled': GameDownloadCancelled
  'game-download-state': GameDownloadState
}
