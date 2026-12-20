// downloads store 状态归并测试：列表时序/source、start→progress→terminal、预检失败、state 快照、dismiss。
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import type {
  GameDownloadCancelled,
  GameDownloadCompleted,
  GameDownloadFailed,
  GameDownloadProgress,
  GameDownloadStarted,
  GameDownloadState,
  GameVersionEntry,
  GameVersionList,
  GameVersionListError,
} from '../messages'

const PATH = 'C:/Games/.minecraft'
const V_RELEASE: GameVersionEntry = {
  id: '1.20.4',
  type: 'release',
  releaseTime: '2023-12-07T12:00:00+00:00',
}
const V_SNAPSHOT: GameVersionEntry = {
  id: '24w01a',
  type: 'snapshot',
  releaseTime: '2024-01-03T10:00:00+00:00',
}

function makeProgress(overrides: Partial<GameDownloadProgress> = {}): GameDownloadProgress {
  return {
    requestId: 1,
    jobId: 'job-1',
    versionId: '1.20.4',
    path: PATH,
    phase: 'download',
    completedBytes: 50,
    totalBytes: 100,
    filesDone: 5,
    filesTotal: 10,
    speedBytesPerSecond: 2048,
    ...overrides,
  }
}

function makeStarted(overrides: Partial<GameDownloadStarted> = {}): GameDownloadStarted {
  return { requestId: 1, jobId: 'job-1', versionId: '1.20.4', path: PATH, source: 'mirror', ...overrides }
}

function makeList(overrides: Partial<GameVersionList> = {}): GameVersionList {
  return {
    requestId: 1,
    source: 'mirror',
    versions: [V_RELEASE, V_SNAPSHOT],
    latestRelease: '1.20.4',
    latestSnapshot: '24w01a',
    ...overrides,
  }
}

function makeCompleted(overrides: Partial<GameDownloadCompleted> = {}): GameDownloadCompleted {
  return { requestId: 1, jobId: 'job-1', versionId: '1.20.4', path: PATH, ...overrides }
}

function makeCancelled(overrides: Partial<GameDownloadCancelled> = {}): GameDownloadCancelled {
  return { requestId: 1, jobId: 'job-1', versionId: '1.20.4', path: PATH, ...overrides }
}

function makeFailed(overrides: Partial<GameDownloadFailed> = {}): GameDownloadFailed {
  return {
    requestId: 1,
    jobId: 'job-1',
    versionId: '1.20.4',
    path: PATH,
    code: 'network',
    message: '网络连接失败',
    ...overrides,
  }
}

let sendMessage: ReturnType<typeof vi.fn>
let store: typeof import('./downloads')
let source: typeof import('./downloadSource')

beforeEach(async () => {
  vi.resetModules()
  localStorage.clear()
  sendMessage = vi.fn()
  window.external = {
    sendMessage,
    receiveMessage: vi.fn(),
  } as unknown as Window['external']
  store = await import('./downloads')
  source = await import('./downloadSource')
  // 既有用例默认把初始 state 同步视为已完成；hydration 专项用例会显式 reset。
  store.downloadStateHydrated.value = true
})

function sent(): Record<string, unknown>[] {
  return sendMessage.mock.calls.map((call) => JSON.parse(String(call[0])) as Record<string, unknown>)
}

async function startedActive(overrides: Partial<GameDownloadStarted> = {}): Promise<void> {
  store.startGameDownload('1.20.4', PATH, 'mirror')
  store.handleGameDownloadStarted(makeStarted(overrides))
}

describe('版本列表加载与归并', () => {
  it('ensureGameVersions 首次发送 list-game-versions：mirror、requestId=1', () => {
    store.ensureGameVersions()
    expect(sent()).toEqual([{ type: 'list-game-versions', requestId: 1, source: 'mirror' }])
    expect(store.gameVersionsLoading.value).toBe(true)
    expect(store.versionListRequestId.value).toBe(1)
  })

  it('接受最新请求的列表响应并保存数据、清 loading', () => {
    store.ensureGameVersions()
    expect(store.handleGameVersionList(makeList())).toBe(true)
    expect(store.gameVersionsLoading.value).toBe(false)
    expect(store.gameVersions.value).toEqual([V_RELEASE, V_SNAPSHOT])
    expect(store.latestRelease.value).toBe('1.20.4')
    expect(store.latestSnapshot.value).toBe('24w01a')
    expect(store.gameVersionsError.value).toBeNull()
  })

  it('过期 requestId 的列表响应被丢弃，最新响应才生效', () => {
    store.loadGameVersions()
    store.loadGameVersions()
    expect(sent().map((m) => m.requestId)).toEqual([1, 2])
    expect(store.handleGameVersionList(makeList({ requestId: 1, versions: [V_RELEASE] }))).toBe(false)
    expect(store.gameVersions.value).toEqual([])
    expect(store.gameVersionsLoading.value).toBe(true)
    expect(store.handleGameVersionList(makeList({ requestId: 2 }))).toBe(true)
    expect(store.gameVersions.value).toEqual([V_RELEASE, V_SNAPSHOT])
  })

  it('source 不匹配的列表响应被丢弃（即使 requestId 最新）', () => {
    store.loadGameVersions()
    expect(store.handleGameVersionList(makeList({ source: 'official' }))).toBe(false)
    expect(store.gameVersionsLoading.value).toBe(true)
    expect(store.gameVersions.value).toEqual([])
  })

  it('列表错误仅接受最新 requestId；过期错误不影响最新 loading', () => {
    store.loadGameVersions()
    store.loadGameVersions()
    const stale: GameVersionListError = { requestId: 1, code: 'network', message: 'old' }
    expect(store.handleGameVersionListError(stale)).toBe(false)
    expect(store.gameVersionsLoading.value).toBe(true)
    expect(store.gameVersionsError.value).toBeNull()
    expect(
      store.handleGameVersionListError({ requestId: 2, code: 'network', message: '新错误' }),
    ).toBe(true)
    expect(store.gameVersionsLoading.value).toBe(false)
    expect(store.gameVersionsError.value?.code).toBe('network')
    expect(store.gameVersionsError.value?.message).toBe('新错误')
  })

  it('切换下载源自动重新加载；清空旧列表与选中；旧源响应被丢弃', async () => {
    store.loadGameVersions()
    store.handleGameVersionList(makeList())
    store.selectedDownloadVersionId.value = '1.20.4'
    source.downloadSource.value = 'official'
    await nextTick()
    expect(sent().at(-1)).toEqual({ type: 'list-game-versions', requestId: 2, source: 'official' })
    expect(store.gameVersions.value).toEqual([])
    expect(store.selectedDownloadVersionId.value).toBe('')
    expect(store.gameVersionsLoading.value).toBe(true)
    // 旧源、旧 requestId 的响应被忽略
    expect(store.handleGameVersionList(makeList({ requestId: 2, source: 'mirror' }))).toBe(false)
    expect(store.handleGameVersionList(makeList({ requestId: 1, source: 'mirror' }))).toBe(false)
    expect(store.handleGameVersionList(makeList({ requestId: 2, source: 'official' }))).toBe(true)
    expect(store.gameVersionsSource.value).toBe('official')
  })

  it('切回页面（ensure）不重复请求已有数据；错误后也可手动重试', () => {
    store.ensureGameVersions()
    store.handleGameVersionList(makeList())
    store.ensureGameVersions()
    expect(sent()).toHaveLength(1)
    store.loadGameVersions()
    store.handleGameVersionListError({ requestId: 2, code: 'network', message: 'x' })
    store.ensureGameVersions()
    expect(sent()).toHaveLength(2)
    store.loadGameVersions()
    expect(sent()).toHaveLength(3)
  })

  it('刷新保留选中（仍存在时），列表刷新后选中版本不存在则清空', () => {
    store.loadGameVersions()
    store.handleGameVersionList(makeList())
    store.selectedDownloadVersionId.value = '1.20.4'
    store.loadGameVersions()
    store.handleGameVersionList(makeList({ requestId: 2, versions: [V_RELEASE, V_SNAPSHOT] }))
    expect(store.selectedDownloadVersionId.value).toBe('1.20.4')
    store.loadGameVersions()
    store.handleGameVersionList(makeList({ requestId: 3, versions: [V_SNAPSHOT] }))
    expect(store.selectedDownloadVersionId.value).toBe('')
  })
})

describe('开始下载：pending → started → progress', () => {
  it('startGameDownload 原样发送 source/path/versionId 并置 pending、清终态', () => {
    store.lastDownloadTerminal.value = {
      kind: 'completed', requestId: 9, jobId: 'old', versionId: '1.0', path: PATH,
    }
    store.lastStartRequestId.value = 9
    const id = store.startGameDownload('1.20.4', PATH, 'official-first')
    expect(id).toBe(10)
    expect(sent()).toEqual([
      { type: 'start-game-download', requestId: 10, versionId: '1.20.4', path: PATH, source: 'official-first' },
    ])
    expect(store.pendingStartRequestId.value).toBe(10)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.downloadBusy.value).toBe(true)
  })

  it('pending 期间再次 start 被拒绝（不发送、不递增）', () => {
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(1)
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBeNull()
    expect(sent()).toHaveLength(1)
    expect(store.pendingStartRequestId.value).toBe(1)
  })

  it('started 设置 active（metadata 初始进度）并清 pending / 终态', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.lastDownloadTerminal.value = {
      kind: 'cancelled', requestId: 0, jobId: 'old', versionId: 'x', path: PATH,
    }
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(true)
    expect(store.activeDownload.value).toEqual({
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: PATH,
      phase: 'metadata',
      completedBytes: 0,
      totalBytes: 0,
      filesDone: 0,
      filesTotal: 0,
      speedBytesPerSecond: 0,
    })
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.downloadBusy.value).toBe(true)
  })

  it('非当前/过期 started 被忽略；重复 started 不重置进度', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    expect(store.handleGameDownloadStarted(makeStarted({ requestId: 99, jobId: 'x' }))).toBe(false)
    expect(store.activeDownload.value).toBeNull()
    expect(store.pendingStartRequestId.value).toBe(1)
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(true)
    const advanced = makeProgress({ completedBytes: 80 })
    store.handleGameDownloadProgress(advanced)
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(true)
    expect(store.activeDownload.value).toEqual(advanced)
  })

  it('started 不能撤销已先到的终态', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    expect(store.handleGameDownloadCompleted(makeCompleted())).toBe(true)
    expect(store.lastDownloadTerminal.value?.kind).toBe('completed')
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(false)
    expect(store.activeDownload.value).toBeNull()
    expect(store.pendingStartRequestId.value).toBeNull()
  })

  it('progress 只更新匹配 jobId 的 active', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadStarted(makeStarted())
    expect(store.handleGameDownloadProgress(makeProgress({ jobId: 'other' }))).toBe(false)
    expect(store.activeDownload.value?.completedBytes).toBe(0)
    const p = makeProgress({ completedBytes: 64, filesDone: 7, phase: 'commit' })
    expect(store.handleGameDownloadProgress(p)).toBe(true)
    expect(store.activeDownload.value).toEqual(p)
  })

  it('无 active 时 progress 被忽略', () => {
    expect(store.handleGameDownloadProgress(makeProgress())).toBe(false)
    expect(store.activeDownload.value).toBeNull()
  })
})

describe('终态：completed / cancelled / failed', () => {
  it('completed 清 active、保存终态，缺失 jobId/requestId 的旧消息被忽略', async () => {
    await startedActive()
    const wrongJob = makeCompleted({ jobId: 'other' })
    expect(store.handleGameDownloadCompleted(wrongJob)).toBe(false)
    expect(store.activeDownload.value?.jobId).toBe('job-1')
    expect(store.handleGameDownloadCompleted(makeCompleted())).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual({
      kind: 'completed', requestId: 1, jobId: 'job-1', versionId: '1.20.4', path: PATH,
    })
    expect(store.pendingStartRequestId.value).toBeNull()
    // 重复 completed 被忽略
    expect(store.handleGameDownloadCompleted(makeCompleted())).toBe(false)
  })

  it('cancelled 按 jobId 匹配 active（requestId 不同也可结束），保存终态', async () => {
    await startedActive()
    expect(store.handleGameDownloadCancelled(makeCancelled({ jobId: 'other' }))).toBe(false)
    expect(store.activeDownload.value).not.toBeNull()
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 7 }))).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual({
      kind: 'cancelled', requestId: 7, jobId: 'job-1', versionId: '1.20.4', path: PATH,
    })
  })

  it('运行时 failed 清匹配 active、保存错误 code/message；非匹配 job 被忽略', async () => {
    await startedActive()
    expect(store.handleGameDownloadFailed(makeFailed({ jobId: 'other' }))).toBe(false)
    expect(store.activeDownload.value).not.toBeNull()
    const failed = makeFailed()
    expect(store.handleGameDownloadFailed(failed)).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual({ kind: 'failed', ...failed })
  })

  it('pending 期间可直接收到 completed / cancelled（started 丢失）', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    expect(store.handleGameDownloadCompleted(makeCompleted())).toBe(true)
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.lastDownloadTerminal.value?.kind).toBe('completed')
    store.startGameDownload('1.20.4', PATH, 'mirror')
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 2 }))).toBe(true)
    expect(store.lastDownloadTerminal.value?.kind).toBe('cancelled')
  })

  it('failed(jobId=null) 仅当 requestId 是 pending 才展示错误，且不覆盖 active', async () => {
    await startedActive()
    // 非 pending 的预检失败（requestId=99）直接忽略，active 不受影响
    expect(
      store.handleGameDownloadFailed(makeFailed({ requestId: 99, jobId: null })),
    ).toBe(false)
    expect(store.activeDownload.value).not.toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()

    // 构造 active 旧任务 + 新 pending（如 state 快照先恢复了旧 active，用户又发起 start）
    store.requestDownloadState()
    store.activeDownload.value = makeProgress({ requestId: 5, jobId: 'old-job' })
    store.pendingStartRequestId.value = 2
    const rejection = makeFailed({
      requestId: 2, jobId: null, code: 'busy', message: '已有下载任务正在进行',
    })
    expect(store.handleGameDownloadFailed(rejection)).toBe(true)
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.activeDownload.value?.jobId).toBe('old-job')
    expect(store.lastDownloadTerminal.value).toEqual({ kind: 'failed', ...rejection })
  })

  it('failed(jobId=null) 的过期 requestId 不展示，不触碰 pending', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    expect(
      store.handleGameDownloadFailed(makeFailed({ requestId: 7, jobId: null, code: 'invalid-path' })),
    ).toBe(false)
    expect(store.pendingStartRequestId.value).toBe(1)
    expect(store.lastDownloadTerminal.value).toBeNull()
  })
})

describe('get-game-download-state 快照归并', () => {
  it('requestDownloadState 无 payload 发送；全新快照设 active 与 lastTerminal', () => {
    store.requestDownloadState()
    expect(sent()).toEqual([{ type: 'get-game-download-state' }])
    const active = makeProgress({ requestId: 3, jobId: 'hydrated' })
    expect(store.handleGameDownloadState({ active, lastTerminal: null })).toBe(true)
    expect(store.activeDownload.value).toEqual(active)
    expect(store.lastDownloadTerminal.value).toBeNull()
    store.requestDownloadState()
    const terminal = {
      kind: 'completed' as const, requestId: 3, jobId: 'hydrated', versionId: '1.20.4', path: PATH,
    }
    store.handleGameDownloadState({ active: null, lastTerminal: terminal })
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual(terminal)
  })

  it('state 可补全 active 与 lastTerminal 同时存在的情况', () => {
    store.requestDownloadState()
    const active = makeProgress({ jobId: 'active-job' })
    const terminal = {
      kind: 'failed' as const, requestId: 0, jobId: null, versionId: 'old', path: PATH, code: 'io', message: 'IO 错误',
    }
    store.handleGameDownloadState({ active, lastTerminal: terminal })
    expect(store.activeDownload.value).toEqual(active)
    expect(store.lastDownloadTerminal.value).toEqual(terminal)
  })

  it('旧快照（active 仍非空）不会清掉先到的新 completed 终态', () => {
    store.requestDownloadState()
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadStarted(makeStarted())
    store.handleGameDownloadProgress(makeProgress({ completedBytes: 90 }))
    store.handleGameDownloadCompleted(makeCompleted())
    const staleState: GameDownloadState = {
      active: makeProgress({ completedBytes: 80 }),
      lastTerminal: null,
    }
    store.handleGameDownloadState(staleState)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value?.kind).toBe('completed')
  })

  it('active=null 的旧快照不会清掉新到的终态', () => {
    store.requestDownloadState()
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadStarted(makeStarted())
    store.handleGameDownloadCompleted(makeCompleted())
    store.handleGameDownloadState({ active: null, lastTerminal: null })
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value?.kind).toBe('completed')
  })

  it('旧快照里的 completed 可以结束本地 active（快照比本地进度更新）', () => {
    store.requestDownloadState()
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadStarted(makeStarted())
    store.handleGameDownloadProgress(makeProgress({ completedBytes: 10 }))
    store.handleGameDownloadState({
      active: null,
      lastTerminal: { kind: 'completed', requestId: 1, jobId: 'job-1', versionId: '1.20.4', path: PATH },
    })
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value?.kind).toBe('completed')
  })

  it('本地 active 存在时，旧快照的 lastTerminal=null 不会影响其他状态', () => {
    store.requestDownloadState()
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadStarted(makeStarted())
    store.handleGameDownloadState({ active: makeProgress({ completedBytes: 70 }), lastTerminal: null })
    expect(store.activeDownload.value?.completedBytes).toBe(70)
  })

  it('state 可解析 pending（active 或终态为当前 pending）', () => {
    store.requestDownloadState()
    store.pendingStartRequestId.value = 1
    store.handleGameDownloadState({
      active: makeProgress({ requestId: 1, jobId: 'job-1' }),
      lastTerminal: null,
    })
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.activeDownload.value?.jobId).toBe('job-1')

    store.resetDownloadsState()
    store.requestDownloadState()
    store.pendingStartRequestId.value = 1
    const failed: GameDownloadState['lastTerminal'] = {
      kind: 'failed', requestId: 1, jobId: null, versionId: '1.20.4', path: PATH, code: 'invalid-path', message: '路径无效',
    }
    store.handleGameDownloadState({ active: null, lastTerminal: failed })
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual(failed)
  })

  it('dismissTerminal 关闭终态且旧快照不会复活它；随后新任务可再次开始', () => {
    store.requestDownloadState()
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadFailed(makeFailed({ jobId: null, code: 'invalid-path' }))
    expect(store.lastDownloadTerminal.value?.kind).toBe('failed')
    store.dismissTerminal()
    expect(store.lastDownloadTerminal.value).toBeNull()
    store.handleGameDownloadState({
      active: null,
      lastTerminal: { kind: 'failed', requestId: 1, jobId: null, versionId: '1.20.4', path: PATH, code: 'invalid-path', message: '路径无效' },
    })
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(2)
  })
})

describe('取消与 requestId 递增', () => {
  it('cancelGameDownload 发送当前 jobId；无 active 时不发送', () => {
    expect(store.cancelGameDownload()).toBe(false)
    expect(sent()).toHaveLength(0)
    return startedActive().then(() => {
      expect(store.cancelGameDownload()).toBe(true)
      expect(sent().at(-1)).toEqual({ type: 'cancel-game-download', jobId: 'job-1' })
    })
  })

  it('连续调用的 requestId 递增；state 中见到的更大 requestId 会被计入', () => {
    store.startGameDownload('1.20.4', PATH, 'mirror')
    store.handleGameDownloadCompleted(makeCompleted())
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(2)
    store.handleGameDownloadCompleted(makeCompleted({ requestId: 2 }))
    store.handleGameDownloadState({ active: null, lastTerminal: null })
    store.requestDownloadState()
    store.handleGameDownloadState({
      active: null,
      lastTerminal: { kind: 'completed', requestId: 20, jobId: 'j20', versionId: 'x', path: PATH },
    })
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(21)
  })
})

describe('竞态回归：hydration gate、busy 预检与旧快照/旧 job', () => {
  it('初始 state 未到前 start 被拒绝；快照恢复旧 active、最大 requestId，可取消并递增', () => {
    store.resetDownloadsState()
    expect(store.downloadStateHydrated.value).toBe(false)
    expect(store.downloadStateHydrating.value).toBe(true)
    store.requestDownloadState()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBeNull()
    expect(sent()).toEqual([{ type: 'get-game-download-state' }])

    const oldActive = makeProgress({ requestId: 5, jobId: 'old-job', completedBytes: 40 })
    expect(store.handleGameDownloadState({ active: oldActive, lastTerminal: null })).toBe(true)
    expect(store.downloadStateHydrated.value).toBe(true)
    expect(store.downloadStateHydrating.value).toBe(false)
    expect(store.activeDownload.value).toEqual(oldActive)
    expect(store.lastStartRequestId.value).toBe(5)
    expect(store.cancelGameDownload()).toBe(true)
    expect(sent().at(-1)).toEqual({ type: 'cancel-game-download', jobId: 'old-job' })
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 5, jobId: 'old-job' }))).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(6)
    expect(store.pendingStartRequestId.value).toBe(6)
  })

  it('初始 state 的 lastTerminal 恢复最大 requestId；旧 requestId 响应不会结束新 pending', () => {
    store.resetDownloadsState()
    store.requestDownloadState()
    const terminal: GameDownloadState['lastTerminal'] = {
      kind: 'failed',
      requestId: 12,
      jobId: null,
      versionId: '1.20.4',
      path: PATH,
      code: 'invalid-path',
      message: '路径无效',
    }
    expect(store.handleGameDownloadState({ active: null, lastTerminal: terminal })).toBe(true)
    expect(store.lastStartRequestId.value).toBe(12)
    expect(store.lastDownloadTerminal.value).toEqual(terminal)
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(13)
    expect(store.lastDownloadTerminal.value).toBeNull()

    expect(store.handleGameDownloadStarted(makeStarted({ requestId: 12, jobId: 'old-job' }))).toBe(false)
    expect(store.handleGameDownloadCompleted(makeCompleted({ requestId: 12, jobId: 'old-job' }))).toBe(false)
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 12, jobId: 'old-job' }))).toBe(false)
    expect(store.handleGameDownloadFailed(makeFailed({ requestId: 12, jobId: null, code: 'busy' }))).toBe(false)
    expect(store.pendingStartRequestId.value).toBe(13)
    expect(store.lastDownloadTerminal.value).toBeNull()

    expect(store.handleGameDownloadStarted(makeStarted({ requestId: 13, jobId: 'new-job' }))).toBe(true)
    expect(store.activeDownload.value?.jobId).toBe('new-job')
  })

  it('reload 后初始 active 的 requestId=1 与新 start 不撞号，旧 job 消息按 jobId 过滤', () => {
    store.resetDownloadsState()
    store.requestDownloadState()
    const oldActive = makeProgress({ requestId: 1, jobId: 'old-job', completedBytes: 40 })
    expect(store.handleGameDownloadState({ active: oldActive, lastTerminal: null })).toBe(true)
    expect(store.lastStartRequestId.value).toBe(1)
    expect(store.cancelGameDownload()).toBe(true)
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 1, jobId: 'old-job' }))).toBe(true)
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(2)
    expect(store.handleGameDownloadStarted(makeStarted({ requestId: 2, jobId: 'new-job' }))).toBe(true)

    expect(store.handleGameDownloadProgress(makeProgress({ requestId: 1, jobId: 'old-job', completedBytes: 99 }))).toBe(false)
    expect(store.handleGameDownloadCompleted(makeCompleted({ requestId: 1, jobId: 'old-job' }))).toBe(false)
    expect(store.activeDownload.value?.jobId).toBe('new-job')
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.handleGameDownloadProgress(makeProgress({ requestId: 2, jobId: 'new-job', completedBytes: 20 }))).toBe(true)
  })

  it('state 同时含旧 active 与 busy 拒绝终态时保留 active（jobId=null 不结束任务）', () => {
    store.resetDownloadsState()
    store.requestDownloadState()
    const oldActive = makeProgress({ requestId: 4, jobId: 'old-job', completedBytes: 300, totalBytes: 1000 })
    const busy: GameDownloadState['lastTerminal'] = {
      kind: 'failed',
      requestId: 2,
      jobId: null,
      versionId: '1.20.4',
      path: PATH,
      code: 'busy',
      message: '已有下载任务正在进行',
    }
    expect(store.handleGameDownloadState({ active: oldActive, lastTerminal: busy })).toBe(true)
    expect(store.activeDownload.value).toEqual(oldActive)
    expect(store.lastDownloadTerminal.value).toEqual(busy)
    expect(store.downloadBusy.value).toBe(true)
    expect(store.cancelGameDownload()).toBe(true)
    expect(sent().at(-1)).toEqual({ type: 'cancel-game-download', jobId: 'old-job' })
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 4, jobId: 'old-job' }))).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(5)
  })

  it('busy 预检失败后迟到的 state active 仍补回旧 job，busy 终态保留且可取消重试', () => {
    // 已 hydration 后再次请求快照，且快照未响应时发出 start；随后收到 busy 预检拒绝。
    store.requestDownloadState()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(1)
    const rejection = makeFailed({ requestId: 1, jobId: null, code: 'busy', message: '已有下载任务正在进行' })
    expect(store.handleGameDownloadFailed(rejection)).toBe(true)
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toEqual({ kind: 'failed', ...rejection })

    const oldActive = makeProgress({ requestId: 4, jobId: 'old-job', completedBytes: 300, totalBytes: 1000 })
    const lateState: GameDownloadState = {
      active: oldActive,
      lastTerminal: { kind: 'failed', ...rejection },
    }
    expect(store.handleGameDownloadState(lateState)).toBe(true)
    expect(store.activeDownload.value).toEqual(oldActive)
    expect(store.lastDownloadTerminal.value).toEqual({ kind: 'failed', ...rejection })
    expect(store.downloadBusy.value).toBe(true)

    // 恢复后的旧 job 进度可以继续推进（不再因为 active=null 被丢掉）。
    expect(store.handleGameDownloadProgress(makeProgress({ requestId: 4, jobId: 'old-job', completedBytes: 500, totalBytes: 1000 }))).toBe(true)
    expect(store.activeDownload.value?.completedBytes).toBe(500)
    expect(store.cancelGameDownload()).toBe(true)
    expect(sent().at(-1)).toEqual({ type: 'cancel-game-download', jobId: 'old-job' })
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 4, jobId: 'old-job' }))).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value?.kind).toBe('cancelled')
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(5)
  })

  it('同一 job 的 progress/state 不回退字节、阶段或文件数；同值可刷新速度', () => {
    store.requestDownloadState()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(1)
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(true)
    const advanced = makeProgress({
      requestId: 1,
      jobId: 'job-1',
      phase: 'download',
      completedBytes: 500,
      totalBytes: 1000,
      filesDone: 5,
      filesTotal: 10,
      speedBytesPerSecond: 100,
    })
    expect(store.handleGameDownloadProgress(advanced)).toBe(true)
    expect(store.handleGameDownloadProgress({ ...advanced, completedBytes: 300 })).toBe(false)
    expect(store.activeDownload.value?.completedBytes).toBe(500)
    expect(store.handleGameDownloadProgress({ ...advanced, phase: 'metadata' })).toBe(false)
    expect(store.activeDownload.value?.phase).toBe('download')
    expect(store.handleGameDownloadProgress({ ...advanced, filesDone: 3 })).toBe(false)
    expect(store.activeDownload.value?.filesDone).toBe(5)
    expect(store.handleGameDownloadProgress({ ...advanced, speedBytesPerSecond: 4096 })).toBe(true)
    expect(store.activeDownload.value?.speedBytesPerSecond).toBe(4096)

    // 同一快照请求之后本地已有更高进度：较旧 state active 不回退本地值。
    expect(store.handleGameDownloadState({ active: makeProgress({ ...advanced, completedBytes: 400 }), lastTerminal: null })).toBe(true)
    expect(store.activeDownload.value?.completedBytes).toBe(500)
    expect(store.handleGameDownloadState({ active: makeProgress({ ...advanced, completedBytes: 600, filesDone: 6 }), lastTerminal: null })).toBe(true)
    expect(store.activeDownload.value?.completedBytes).toBe(600)
    expect(store.handleGameDownloadProgress({ ...advanced, completedBytes: 550 })).toBe(false)
    expect(store.activeDownload.value?.completedBytes).toBe(600)
  })

  it('新任务的 active 不会被旧 state 快照或旧 job 消息覆盖', () => {
    store.requestDownloadState()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(1)
    expect(store.handleGameDownloadStarted(makeStarted({ jobId: 'new-job' }))).toBe(true)
    expect(store.handleGameDownloadProgress(makeProgress({ jobId: 'new-job', completedBytes: 250, totalBytes: 1000 }))).toBe(true)

    expect(store.handleGameDownloadState({
      active: makeProgress({ requestId: 4, jobId: 'old-job', completedBytes: 900, totalBytes: 1000 }),
      lastTerminal: { kind: 'completed', requestId: 4, jobId: 'old-job', versionId: '1.20.4', path: PATH },
    })).toBe(true)
    expect(store.activeDownload.value?.jobId).toBe('new-job')
    expect(store.activeDownload.value?.completedBytes).toBe(250)
    expect(store.lastDownloadTerminal.value).toBeNull()

    expect(store.handleGameDownloadProgress(makeProgress({ requestId: 4, jobId: 'old-job', completedBytes: 950 }))).toBe(false)
    expect(store.handleGameDownloadCompleted(makeCompleted({ requestId: 4, jobId: 'old-job' }))).toBe(false)
    expect(store.handleGameDownloadFailed(makeFailed({ requestId: 4, jobId: 'old-job' }))).toBe(false)
    expect(store.handleGameDownloadCancelled(makeCancelled({ requestId: 4, jobId: 'old-job' }))).toBe(false)
    expect(store.activeDownload.value?.jobId).toBe('new-job')
    expect(store.pendingStartRequestId.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()
  })

  it('dismiss 终态后旧 state 的 active 不复活已结束 job；新任务可开始', () => {
    store.requestDownloadState()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(1)
    expect(store.handleGameDownloadStarted(makeStarted())).toBe(true)
    expect(store.handleGameDownloadCompleted(makeCompleted())).toBe(true)
    store.dismissTerminal()
    const staleState: GameDownloadState = {
      active: makeProgress({ requestId: 1, jobId: 'job-1', completedBytes: 100 }),
      lastTerminal: null,
    }
    expect(store.handleGameDownloadState(staleState)).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()

    // 即使快照是在 dismiss 之后才请求的（全量采用分支），已结束的 job 也不能复活。
    store.requestDownloadState()
    expect(store.handleGameDownloadState(staleState)).toBe(true)
    expect(store.activeDownload.value).toBeNull()
    expect(store.lastDownloadTerminal.value).toBeNull()
    expect(store.startGameDownload('1.20.4', PATH, 'mirror')).toBe(2)
  })
})
