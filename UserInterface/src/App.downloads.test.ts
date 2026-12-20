// App.vue 下载消息接线测试：双 rAF 启动状态请求、全部下载响应分发、
// completed 匹配目录才刷新扫描，以及失败/取消消息经全局监听落到 store。
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const GAME_PATH = 'C:/Games/.minecraft'
const OTHER_PATH = 'D:/Other/.minecraft'
const RELEASE = {
  id: '1.20.4',
  type: 'release',
  releaseTime: '2023-12-07T12:00:00+00:00',
} as const
const GAME_ITEM = {
  id: 'old-version',
  isVanilla: true,
  mcVersion: '1.19.4',
  loader: 'Vanilla',
  loaderIcon: 'grass',
}

interface FakeExternal {
  sendMessage: ReturnType<typeof vi.fn>
  receiveMessage: ReturnType<typeof vi.fn>
  deliver: (message: string) => void
}

function fakeExternal(): FakeExternal {
  let receiver: ((message: string) => void) | undefined
  return {
    sendMessage: vi.fn(),
    receiveMessage: vi.fn((callback: (message: string) => void) => { receiver = callback }),
    deliver(message: string) { receiver?.(message) },
  }
}

let external: FakeExternal

function sentMessages(target: FakeExternal): Array<Record<string, unknown>> {
  return target.sendMessage.mock.calls.map((call) => JSON.parse(String(call[0])) as Record<string, unknown>)
}

function lastSent(target: FakeExternal): Record<string, unknown> {
  const messages = sentMessages(target)
  const last = messages[messages.length - 1]
  if (!last) throw new Error('expected at least one native message')
  return last
}

function deliver(type: string, payload: Record<string, unknown> = {}): void {
  external.deliver(JSON.stringify({ type, ...payload }))
}

function stubFrames(): FrameRequestCallback[] {
  const queue: FrameRequestCallback[] = []
  vi.stubGlobal('requestAnimationFrame', vi.fn((callback: FrameRequestCallback) => {
    queue.push(callback)
    return queue.length
  }))
  return queue
}

function stubImmediateFrames(): void {
  vi.stubGlobal('requestAnimationFrame', vi.fn((callback: FrameRequestCallback) => {
    callback(0)
    return 1
  }))
}

function stepFrame(queue: FrameRequestCallback[]): void {
  const callback = queue.shift()
  if (!callback) throw new Error('expected a queued animation frame')
  callback(0)
}

async function loadApp() {
  const [routerModule, appModule, downloads, gamesModule, localeModule] = await Promise.all([
    import('./router'),
    import('./App.vue'),
    import('./stores/downloads'),
    import('./stores/games'),
    import('./stores/locale'),
  ])
  const router = routerModule.default
  await router.push('/downloads')
  await router.isReady()
  return { router, App: appModule.default, downloads, gamesModule, localeModule }
}

type AppHarness = Awaited<ReturnType<typeof loadApp>>

function mountApp(h: AppHarness) {
  return mount(h.App, {
    global: {
      plugins: [h.router],
      stubs: { teleport: { template: '<div><slot /></div>' } },
    },
  })
}

type MountedApp = ReturnType<typeof mountApp>

async function setupApp() {
  stubImmediateFrames()
  const h = await loadApp()
  const wrapper = mountApp(h)
  await flushPromises()
  await flushPromises()
  // 初始 state 到达后才允许开始新下载；先交付空快照，专用 hydration 用例自行驱动快照。
  deliver('game-download-state', { active: null, lastTerminal: null })
  await flushPromises()
  return { ...h, wrapper }
}

function findButton(wrapper: MountedApp, label: string) {
  return wrapper.findAll('button').find((button) => button.text().includes(label))
}

beforeEach(() => {
  vi.resetModules()
  localStorage.clear()
  localStorage.setItem('language', 'zh-CN')
  localStorage.setItem('game-path-pref', GAME_PATH)
  localStorage.setItem('download-source', 'mirror')
  window.location.hash = '#/downloads'
  external = fakeExternal()
  window.external = external as unknown as Window['external']
})

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('App.vue 下载消息接线', () => {
  it('双 rAF 后发送状态同步请求，经全局监听补水进行中任务与终态', async () => {
    const queue = stubFrames()
    const h = await loadApp()
    const wrapper = mountApp(h)
    const { t } = h.localeModule

    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
    ])
    expect(queue).toHaveLength(1)

    stepFrame(queue)
    await flushPromises()
    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
    ])
    expect(queue).toHaveLength(1)

    stepFrame(queue)
    await flushPromises()
    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
      { type: 'set-language', language: 'zh-CN' },
      { type: 'set-download-source', source: 'mirror' },
      { type: 'scan-java' },
      { type: 'scan-games', path: GAME_PATH },
      { type: 'list-accounts' },
      { type: 'get-game-download-state' },
    ])

    deliver('game-download-state', {
      active: {
        requestId: 5,
        jobId: 'job-5',
        versionId: '1.20.4',
        path: GAME_PATH,
        phase: 'download',
        completedBytes: 512,
        totalBytes: 1024,
        filesDone: 2,
        filesTotal: 10,
        speedBytesPerSecond: 256,
      },
      lastTerminal: null,
    })
    await flushPromises()
    expect(h.downloads.activeDownload.value?.jobId).toBe('job-5')
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('50%')

    // 后到的权威 state 快照（active null）显示最近终态并清掉 active。
    deliver('game-download-state', {
      active: null,
      lastTerminal: { kind: 'cancelled', requestId: 5, jobId: 'job-5', versionId: '1.20.4', path: GAME_PATH },
    })
    await flushPromises()
    expect(h.downloads.activeDownload.value).toBeNull()
    expect(h.downloads.lastDownloadTerminal.value?.kind).toBe('cancelled')
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(false)
    expect(wrapper.text()).toContain(t('downloads.cancelledTitle'))
    wrapper.unmount()
  })

  it('completed 的 path 等于当前目录时触发 scan-games；进度经全局监听更新', async () => {
    const h = await setupApp()
    const { t } = h.localeModule
    const { wrapper, downloads, gamesModule } = h

    deliver('game-version-list', {
      requestId: 1,
      source: 'mirror',
      versions: [RELEASE],
      latestRelease: '1.20.4',
      latestSnapshot: '',
    })
    await flushPromises()
    expect(wrapper.find('[data-version-id="1.20.4"]').exists()).toBe(true)

    gamesModule.scanningGames.value = false
    gamesModule.games.value = [GAME_ITEM]
    await flushPromises()

    expect(downloads.startGameDownload('1.20.4', GAME_PATH, 'mirror')).toBe(1)
    await flushPromises()
    deliver('game-download-started', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    await flushPromises()
    expect(downloads.activeDownload.value?.jobId).toBe('job-1')

    deliver('game-download-progress', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
      phase: 'download',
      completedBytes: 500,
      totalBytes: 1000,
      filesDone: 1,
      filesTotal: 4,
      speedBytesPerSecond: 100,
    })
    await flushPromises()
    expect(wrapper.get('[role="progressbar"]').attributes('aria-valuenow')).toBe('500')
    expect(wrapper.get('[role="progressbar"]').attributes('aria-valuemax')).toBe('1000')
    expect(wrapper.text()).toContain('50%')

    const before = sentMessages(external).filter((message) => message.type === 'scan-games').length
    deliver('game-download-completed', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
    })
    await flushPromises()

    const scans = sentMessages(external).filter((message) => message.type === 'scan-games')
    expect(scans).toHaveLength(before + 1)
    expect(scans[scans.length - 1]).toEqual({ type: 'scan-games', path: GAME_PATH })
    expect(gamesModule.scanningGames.value).toBe(true)
    expect(gamesModule.gamePath.value).toBe(GAME_PATH)
    expect(gamesModule.games.value.map((game) => game.id)).toEqual(['old-version'])
    expect(downloads.activeDownload.value).toBeNull()
    expect(downloads.lastDownloadTerminal.value?.kind).toBe('completed')
    expect(wrapper.text()).toContain(t('downloads.completedTitle'))
    expect(wrapper.text()).toContain(GAME_PATH)
    wrapper.unmount()
  })

  it('completed 的 path 与当前目录不同时不覆盖 gamePath 也不触发扫描', async () => {
    const h = await setupApp()
    const { wrapper, downloads, gamesModule } = h

    gamesModule.scanningGames.value = false
    gamesModule.games.value = [GAME_ITEM]
    await flushPromises()

    expect(downloads.startGameDownload('1.20.4', OTHER_PATH, 'mirror')).toBe(1)
    await flushPromises()
    deliver('game-download-started', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: OTHER_PATH,
      source: 'mirror',
    })
    await flushPromises()
    deliver('game-download-completed', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: OTHER_PATH,
    })
    await flushPromises()

    expect(gamesModule.gamePath.value).toBe(GAME_PATH)
    expect(gamesModule.games.value.map((game) => game.id)).toEqual(['old-version'])
    expect(gamesModule.scanningGames.value).toBe(false)
    expect(sentMessages(external).filter((message) => message.type === 'scan-games')).toHaveLength(1)
    expect(downloads.lastDownloadTerminal.value).toMatchObject({ kind: 'completed', path: OTHER_PATH })
    expect(wrapper.text()).toContain(OTHER_PATH)
    wrapper.unmount()
  })

  it('completed 路径仅分隔符/尾部分隔符/Windows 大小写不同仍触发扫描，且保留原始显示路径', async () => {
    const h = await setupApp()
    const { wrapper, downloads, gamesModule } = h
    const displayPath = 'c:\\Games\\.minecraft\\'

    gamesModule.gamePath.value = displayPath
    gamesModule.scanningGames.value = false
    gamesModule.games.value = [GAME_ITEM]
    await flushPromises()

    expect(downloads.startGameDownload('1.20.4', displayPath, 'mirror')).toBe(1)
    await flushPromises()
    deliver('game-download-started', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: displayPath,
      source: 'mirror',
    })
    await flushPromises()

    const before = sentMessages(external).filter((message) => message.type === 'scan-games').length
    deliver('game-download-completed', {
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
    })
    await flushPromises()

    const scans = sentMessages(external).filter((message) => message.type === 'scan-games')
    expect(scans).toHaveLength(before + 1)
    expect(scans[scans.length - 1]).toEqual({ type: 'scan-games', path: displayPath })
    expect(gamesModule.gamePath.value).toBe(displayPath)
    expect(gamesModule.scanningGames.value).toBe(true)
    expect(gamesModule.games.value.map((game) => game.id)).toEqual(['old-version'])
    expect(downloads.lastDownloadTerminal.value).toMatchObject({ kind: 'completed', path: GAME_PATH })
    wrapper.unmount()
  })

  it('全局监听分发列表错误、预检失败、运行时失败与取消消息', async () => {
    const h = await setupApp()
    const { t } = h.localeModule
    const { wrapper, downloads } = h

    deliver('game-version-list-error', {
      requestId: 1,
      code: 'network',
      message: '无法连接版本列表服务',
    })
    await flushPromises()
    expect(downloads.gameVersionsError.value?.code).toBe('network')
    expect(wrapper.text()).toContain('无法连接版本列表服务')
    expect(wrapper.text()).toContain(t('downloads.errorCode', { code: 'network' }))

    const listRetry = findButton(wrapper, t('downloads.retry'))
    expect(listRetry).toBeDefined()
    await listRetry!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({ type: 'list-game-versions', requestId: 2, source: 'mirror' })

    deliver('game-version-list', {
      requestId: 2,
      source: 'mirror',
      versions: [RELEASE],
      latestRelease: '1.20.4',
      latestSnapshot: '',
    })
    await flushPromises()
    await wrapper.get('[data-version-id="1.20.4"]').trigger('click')
    await findButton(wrapper, t('downloads.install'))!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 1,
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })

    deliver('game-download-failed', {
      requestId: 1,
      jobId: null,
      versionId: '1.20.4',
      path: GAME_PATH,
      code: 'invalid-path',
      message: '目标目录无效。',
    })
    await flushPromises()
    expect(downloads.lastDownloadTerminal.value).toMatchObject({
      kind: 'failed',
      jobId: null,
      code: 'invalid-path',
      requestId: 1,
    })
    expect(wrapper.text()).toContain('目标目录无效。')
    expect(wrapper.text()).toContain(t('downloads.errorCode', { code: 'invalid-path' }))

    await findButton(wrapper, t('downloads.retryDownload'))!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 2,
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    expect(downloads.pendingStartRequestId.value).toBe(2)

    deliver('game-download-started', {
      requestId: 2,
      jobId: 'job-2',
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    await flushPromises()
    expect(downloads.activeDownload.value?.jobId).toBe('job-2')

    // 进入 active 后，迟到的 null jobId 失败不得覆盖 active/终态。
    deliver('game-download-failed', {
      requestId: 2,
      jobId: null,
      versionId: '1.20.4',
      path: GAME_PATH,
      code: 'busy',
      message: '迟到失败',
    })
    await flushPromises()
    expect(downloads.activeDownload.value?.jobId).toBe('job-2')
    expect(downloads.lastDownloadTerminal.value).toBeNull()

    deliver('game-download-progress', {
      requestId: 2,
      jobId: 'job-2',
      versionId: '1.20.4',
      path: GAME_PATH,
      phase: 'download',
      completedBytes: 256,
      totalBytes: 1024,
      filesDone: 1,
      filesTotal: 4,
      speedBytesPerSecond: 64,
    })
    await flushPromises()
    const bar = wrapper.get('[role="progressbar"]')
    expect(bar.attributes('aria-valuenow')).toBe('256')
    expect(bar.attributes('aria-valuemax')).toBe('1024')

    deliver('game-download-failed', {
      requestId: 2,
      jobId: 'job-2',
      versionId: '1.20.4',
      path: GAME_PATH,
      code: 'network',
      message: '下载中断。',
    })
    await flushPromises()
    expect(downloads.activeDownload.value).toBeNull()
    expect(downloads.lastDownloadTerminal.value).toMatchObject({
      kind: 'failed',
      jobId: 'job-2',
      code: 'network',
      requestId: 2,
    })
    expect(wrapper.text()).toContain('下载中断。')

    await findButton(wrapper, t('downloads.retryDownload'))!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 3,
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    deliver('game-download-started', {
      requestId: 3,
      jobId: 'job-3',
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    await flushPromises()
    deliver('game-download-cancelled', {
      requestId: 3,
      jobId: 'job-3',
      versionId: '1.20.4',
      path: GAME_PATH,
    })
    await flushPromises()
    expect(downloads.activeDownload.value).toBeNull()
    expect(downloads.lastDownloadTerminal.value).toMatchObject({
      kind: 'cancelled',
      jobId: 'job-3',
      requestId: 3,
    })
    expect(wrapper.text()).toContain(t('downloads.cancelledTitle'))
    wrapper.unmount()
  })
})
