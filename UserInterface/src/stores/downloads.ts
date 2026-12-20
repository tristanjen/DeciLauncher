// 游戏下载共享状态（Vue ref，无 Pinia）。
// - 版本列表：只接受最新 requestId 且 source 与当前下载源一致的响应/错误。
// - 下载任务：pending start → started(active) → progress → terminal；active 以 jobId 识别，
//   终态/进度不匹配当前 jobId 的消息一律忽略，同一 job 的旧进度不会回退字节。
// - get-game-download-state 快照只在启动时补全状态；首次快照到齐前禁止发起下载，
//   requestId 从快照见过的最大值递增，本地新消息优先，旧快照不会清掉新终态/新任务。
import { computed, ref, watch } from 'vue'
import { sendNative } from '../native'
import { downloadSource, type DownloadSource } from './downloadSource'
import type {
  GameDownloadCancelled,
  GameDownloadCompleted,
  GameDownloadFailed,
  GameDownloadPhase,
  GameDownloadProgress,
  GameDownloadStarted,
  GameDownloadState,
  GameDownloadTerminal,
  GameVersionEntry,
  GameVersionList,
  GameVersionListError,
} from '../messages'

// ---------------------------------------------------------------------------
// 版本列表
// ---------------------------------------------------------------------------

export const gameVersions = ref<GameVersionEntry[]>([])
export const gameVersionsLoading = ref(false)
export const gameVersionsError = ref<GameVersionListError | null>(null)
/** 最近一次 list-game-versions 请求对应的 source（尚未请求时为 null） */
export const gameVersionsSource = ref<DownloadSource | null>(null)
/** 最新一次 list-game-versions 的 requestId（0 表示尚未请求） */
export const versionListRequestId = ref(0)
export const latestRelease = ref('')
export const latestSnapshot = ref('')
export const selectedDownloadVersionId = ref('')

// ---------------------------------------------------------------------------
// 下载任务
// ---------------------------------------------------------------------------

/** 当前进行中的下载（含 state 快照补全的任务） */
export const activeDownload = ref<GameDownloadProgress | null>(null)
/** 已发出 start-game-download、尚未收到 started 的 requestId（无则为 null） */
export const pendingStartRequestId = ref<number | null>(null)
/** 最近一次终态；新任务开始（或发出 start）时清空 */
export const lastDownloadTerminal = ref<GameDownloadTerminal | null>(null)
/** 已使用的最大 start requestId；仅用于递增生成，不参与展示 */
export const lastStartRequestId = ref(0)

/** 首次 get-game-download-state 是否已到达；同步前不能开始新下载（requestId 可能与快照撞号）。 */
export const downloadStateHydrated = ref(false)
export const downloadStateHydrating = computed(() => !downloadStateHydrated.value)

/** 在途任务或等待 start 确认时锁定安装/目录切换 */
export const downloadBusy = computed(
  () => activeDownload.value !== null || pendingStartRequestId.value !== null,
)

// 本地下载状态每变化一次 + 1；状态请求发出时记录当时的值。
let downloadRevision = 0
let stateRequestRevision = 0
// 用户已关闭终态：旧状态快照不得把它重新展示出来。
let terminalDismissed = false
// 本地已经见过终态的 jobId：即使终态被 dismiss/清除，旧快照的 active 也不能让它复活。
const locallyEndedJobIds = new Set<string>()
const PHASE_ORDER: Record<GameDownloadPhase, number> = { metadata: 0, download: 1, commit: 2 }

/** 同一 job 的较旧进度：字节数、阶段或文件数任一倒退即视为过期（仍允许同值刷新速度）。 */
function isStaleProgress(candidate: GameDownloadProgress, current: GameDownloadProgress): boolean {
  if (candidate.completedBytes !== current.completedBytes) {
    return candidate.completedBytes < current.completedBytes
  }
  if (candidate.phase !== current.phase) {
    return PHASE_ORDER[candidate.phase] < PHASE_ORDER[current.phase]
  }
  if (candidate.filesDone !== current.filesDone) {
    return candidate.filesDone < current.filesDone
  }
  return false
}

/** active 的终态身份只看 jobId；jobId 为 null 的预检失败永不匹配 active。 */
function terminalEndsActive(terminal: GameDownloadTerminal, active: GameDownloadProgress): boolean {
  return terminal.jobId !== null && terminal.jobId === active.jobId
}

function markJobEnded(jobId: string | null): void {
  if (jobId !== null) locallyEndedJobIds.add(jobId)
}

function observeRequestId(requestId: number): void {
  if (requestId > lastStartRequestId.value) lastStartRequestId.value = requestId
}

// ---------------------------------------------------------------------------
// 动作
// ---------------------------------------------------------------------------

/** 发起一次版本列表加载；立即标记 loading 并清掉上一次错误。 */
export function loadGameVersions(): number {
  const source = downloadSource.value
  const requestId = versionListRequestId.value + 1
  const sourceChanged = gameVersionsSource.value !== source
  versionListRequestId.value = requestId
  gameVersionsSource.value = source
  gameVersionsLoading.value = true
  gameVersionsError.value = null
  if (sourceChanged) {
    gameVersions.value = []
    latestRelease.value = ''
    latestSnapshot.value = ''
    selectedDownloadVersionId.value = ''
  }
  sendNative('list-game-versions', { requestId, source })
  return requestId
}

/** 首次进入下载页时调用：已有当前 source 的数据/请求则保留，否则加载。 */
export function ensureGameVersions(): void {
  if (versionListRequestId.value > 0 && gameVersionsSource.value === downloadSource.value) return
  loadGameVersions()
}

/** 下载源变化且此前已加载过列表时自动重新加载（在途旧请求的响应会被丢弃）。 */
watch(downloadSource, (source) => {
  if (versionListRequestId.value === 0) return
  if (gameVersionsSource.value === source) return
  loadGameVersions()
})

/**
 * 发起下载。active 或 pending 时拒绝（返回 null），避免重复 start。
 * 初始 state 同步完成前也拒绝：请求号要避开快照里的旧 requestId。
 * requestId 在已见最大值基础上递增；调用后 lastTerminal 清空、pending 置位。
 */
export function startGameDownload(
  versionId: string,
  path: string,
  source: DownloadSource = downloadSource.value,
): number | null {
  if (downloadStateHydrating.value) return null
  if (downloadBusy.value) return null
  if (!versionId || !path) return null
  const requestId = lastStartRequestId.value + 1
  lastStartRequestId.value = requestId
  pendingStartRequestId.value = requestId
  lastDownloadTerminal.value = null
  terminalDismissed = false
  downloadRevision += 1
  sendNative('start-game-download', { requestId, versionId, path, source })
  return requestId
}

/** 向当前 active 任务发送取消请求（实际清理由 cancelled 终态完成）。 */
export function cancelGameDownload(): boolean {
  const active = activeDownload.value
  if (!active) return false
  sendNative('cancel-game-download', { jobId: active.jobId })
  return true
}

/** 启动时（双 rAF 后）请求下载状态快照；记录发出时的本地 revision 以判断先后。 */
export function requestDownloadState(): void {
  stateRequestRevision = downloadRevision
  sendNative('get-game-download-state')
}

/** 关闭最近终态提示（不改变 active；旧状态快照不会把它带回来）。 */
export function dismissTerminal(): void {
  if (lastDownloadTerminal.value === null) return
  lastDownloadTerminal.value = null
  terminalDismissed = true
  downloadRevision += 1
}

// ---------------------------------------------------------------------------
// 版本列表消息归并
// ---------------------------------------------------------------------------

export function handleGameVersionList(payload: GameVersionList): boolean {
  if (payload.requestId !== versionListRequestId.value) return false
  if (payload.source !== downloadSource.value) return false
  if (payload.source !== gameVersionsSource.value) return false
  gameVersionsLoading.value = false
  gameVersionsError.value = null
  gameVersions.value = payload.versions
  latestRelease.value = payload.latestRelease
  latestSnapshot.value = payload.latestSnapshot
  if (
    selectedDownloadVersionId.value !== '' &&
    !payload.versions.some((v) => v.id === selectedDownloadVersionId.value)
  ) {
    selectedDownloadVersionId.value = ''
  }
  return true
}

export function handleGameVersionListError(payload: GameVersionListError): boolean {
  if (payload.requestId !== versionListRequestId.value) return false
  if (gameVersionsSource.value !== downloadSource.value) return false
  gameVersionsLoading.value = false
  gameVersionsError.value = payload
  return true
}

// ---------------------------------------------------------------------------
// 下载任务消息归并
// ---------------------------------------------------------------------------

function acceptTerminal(terminal: GameDownloadTerminal): void {
  activeDownload.value = null
  markJobEnded(terminal.jobId)
  if (pendingStartRequestId.value === terminal.requestId) pendingStartRequestId.value = null
  lastDownloadTerminal.value = terminal
  terminalDismissed = false
  downloadRevision += 1
}

export function handleGameDownloadStarted(payload: GameDownloadStarted): boolean {
  const active = activeDownload.value
  if (active && active.jobId === payload.jobId) {
    // 同一任务的重复 started：幂等，不重置进度。
    if (pendingStartRequestId.value === payload.requestId) pendingStartRequestId.value = null
    return true
  }
  if (pendingStartRequestId.value !== payload.requestId) return false
  const terminal = lastDownloadTerminal.value
  if (
    terminal !== null &&
    terminal.requestId === payload.requestId &&
    (terminal.jobId === null || terminal.jobId === payload.jobId)
  ) {
    // 终态已先到：迟到的 started 不得复活任务。
    pendingStartRequestId.value = null
    return false
  }
  observeRequestId(payload.requestId)
  activeDownload.value = {
    requestId: payload.requestId,
    jobId: payload.jobId,
    versionId: payload.versionId,
    path: payload.path,
    phase: 'metadata',
    completedBytes: 0,
    totalBytes: 0,
    filesDone: 0,
    filesTotal: 0,
    speedBytesPerSecond: 0,
  }
  pendingStartRequestId.value = null
  lastDownloadTerminal.value = null
  terminalDismissed = false
  downloadRevision += 1
  return true
}

export function handleGameDownloadProgress(payload: GameDownloadProgress): boolean {
  const active = activeDownload.value
  if (!active || active.jobId !== payload.jobId) return false
  observeRequestId(payload.requestId)
  if (isStaleProgress(payload, active)) return false
  activeDownload.value = payload
  downloadRevision += 1
  return true
}

export function handleGameDownloadCompleted(payload: GameDownloadCompleted): boolean {
  const active = activeDownload.value
  const matchesActive = active !== null && active.jobId === payload.jobId
  const matchesPending =
    active === null && pendingStartRequestId.value === payload.requestId
  if (!matchesActive && !matchesPending) return false
  observeRequestId(payload.requestId)
  acceptTerminal({
    kind: 'completed',
    requestId: payload.requestId,
    jobId: payload.jobId,
    versionId: payload.versionId,
    path: payload.path,
  })
  return true
}

export function handleGameDownloadFailed(payload: GameDownloadFailed): boolean {
  const terminal: GameDownloadTerminal = {
    kind: 'failed',
    requestId: payload.requestId,
    jobId: payload.jobId,
    versionId: payload.versionId,
    path: payload.path,
    code: payload.code,
    message: payload.message,
  }
  if (payload.jobId === null) {
    // start 预检拒绝：只当它属于当前 pending 才展示；保留可能仍活跃的旧任务。
    if (pendingStartRequestId.value !== payload.requestId) return false
    pendingStartRequestId.value = null
    lastDownloadTerminal.value = terminal
    terminalDismissed = false
    downloadRevision += 1
    observeRequestId(payload.requestId)
    return true
  }
  const active = activeDownload.value
  const matchesActive = active !== null && active.jobId === payload.jobId
  const matchesPending =
    active === null && pendingStartRequestId.value === payload.requestId
  if (!matchesActive && !matchesPending) return false
  observeRequestId(payload.requestId)
  acceptTerminal(terminal)
  return true
}

export function handleGameDownloadCancelled(payload: GameDownloadCancelled): boolean {
  const active = activeDownload.value
  const matchesActive = active !== null && active.jobId === payload.jobId
  const matchesPending =
    active === null && pendingStartRequestId.value === payload.requestId
  if (!matchesActive && !matchesPending) return false
  observeRequestId(payload.requestId)
  acceptTerminal({
    kind: 'cancelled',
    requestId: payload.requestId,
    jobId: payload.jobId,
    versionId: payload.versionId,
    path: payload.path,
  })
  return true
}

export function handleGameDownloadState(payload: GameDownloadState): boolean {
  const snapshotActive = payload.active
  const snapshotTerminal = payload.lastTerminal
  if (snapshotActive) observeRequestId(snapshotActive.requestId)
  if (snapshotTerminal) observeRequestId(snapshotTerminal.requestId)

  const hasNewerLocal = downloadRevision > stateRequestRevision

  if (!hasNewerLocal) {
    // 请求发出后本地没有新消息：快照就是当前全貌，直接采用。
    const snapshotActiveEnded =
      snapshotActive !== null && locallyEndedJobIds.has(snapshotActive.jobId)
    activeDownload.value = snapshotActiveEnded ? null : snapshotActive
    lastDownloadTerminal.value = snapshotTerminal
    if (snapshotTerminal) markJobEnded(snapshotTerminal.jobId)
    if (
      snapshotActive &&
      pendingStartRequestId.value !== null &&
      snapshotActive.requestId === pendingStartRequestId.value
    ) {
      pendingStartRequestId.value = null
    }
    if (
      snapshotTerminal &&
      pendingStartRequestId.value !== null &&
      snapshotTerminal.requestId === pendingStartRequestId.value
    ) {
      pendingStartRequestId.value = null
    }
    // 同一任务的 active 与终态同时出现时，终态更新。
    if (
      !snapshotActiveEnded &&
      snapshotActive &&
      snapshotTerminal &&
      terminalEndsActive(snapshotTerminal, snapshotActive)
    ) {
      activeDownload.value = null
      markJobEnded(snapshotActive.jobId)
    }
    terminalDismissed = false
    downloadStateHydrated.value = true
    return true
  }

  // 本地在请求后收到过新消息：本地非空状态优先；快照只补空缺。
  const localTerminal = lastDownloadTerminal.value

  // 1) 快照终态：只在本地还没有终态时，用来结束匹配的 active/pending 或补全空状态。
  if (snapshotTerminal && localTerminal === null) {
    const pendingMatch =
      pendingStartRequestId.value !== null &&
      snapshotTerminal.requestId === pendingStartRequestId.value
    const active = activeDownload.value
    const activeMatch = active !== null && terminalEndsActive(snapshotTerminal, active)
    if (activeMatch || pendingMatch) {
      if (pendingMatch) pendingStartRequestId.value = null
      if (activeMatch && active) {
        activeDownload.value = null
        markJobEnded(active.jobId)
      }
      markJobEnded(snapshotTerminal.jobId)
      lastDownloadTerminal.value = snapshotTerminal
      terminalDismissed = false
    } else if (
      activeDownload.value === null &&
      pendingStartRequestId.value === null &&
      !terminalDismissed
    ) {
      markJobEnded(snapshotTerminal.jobId)
      lastDownloadTerminal.value = snapshotTerminal
      terminalDismissed = false
    }
  }

  // 2) 快照 active：同一 job 只前进不回退；本地无任务时只补回尚未在本地结束的 job。
  //    busy 等预检失败（jobId:null）的 lastTerminal 不影响旧 active 的补回。
  if (snapshotActive) {
    const current = activeDownload.value
    if (current !== null) {
      if (current.jobId === snapshotActive.jobId && !isStaleProgress(snapshotActive, current)) {
        activeDownload.value = snapshotActive
        if (pendingStartRequestId.value === snapshotActive.requestId) {
          pendingStartRequestId.value = null
        }
      }
    } else {
      const pending = pendingStartRequestId.value
      const snapshotEnded =
        snapshotTerminal !== null &&
        snapshotTerminal.jobId !== null &&
        snapshotTerminal.jobId === snapshotActive.jobId
      const endedLocally = locallyEndedJobIds.has(snapshotActive.jobId)
      const terminalAllowsAdoption = localTerminal === null || localTerminal.jobId === null
      if (
        !endedLocally &&
        !snapshotEnded &&
        terminalAllowsAdoption &&
        (pending === null || pending === snapshotActive.requestId)
      ) {
        activeDownload.value = snapshotActive
        if (pending !== null) pendingStartRequestId.value = null
      }
    }
  }

  downloadStateHydrated.value = true
  return true
}

/** 仅供测试复位模块级状态（生产代码不调用）。 */
export function resetDownloadsState(): void {
  gameVersions.value = []
  gameVersionsLoading.value = false
  gameVersionsError.value = null
  gameVersionsSource.value = null
  versionListRequestId.value = 0
  latestRelease.value = ''
  latestSnapshot.value = ''
  selectedDownloadVersionId.value = ''
  activeDownload.value = null
  pendingStartRequestId.value = null
  lastDownloadTerminal.value = null
  lastStartRequestId.value = 0
  downloadStateHydrated.value = false
  downloadRevision = 0
  stateRequestRevision = 0
  terminalDismissed = false
  locallyEndedJobIds.clear()
}
