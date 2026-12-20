// DownloadsView 组件测试：默认镜像源加载、筛选/搜索/空态、安装 payload、
// 已安装禁用、active 进度与取消、预检失败重试、下载源切换、切页状态保留。
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import type { Component } from 'vue'
import type { GameVersionEntry, GameVersionList } from '../messages'
import type { DownloadSource } from '../stores/downloadSource'

const GAME_PATH = 'C:/Games/.minecraft'

const RELEASE: GameVersionEntry = {
  id: '1.20.4',
  type: 'release',
  releaseTime: '2023-12-07T12:00:00+00:00',
}
const SNAPSHOT: GameVersionEntry = {
  id: '24w01a',
  type: 'snapshot',
  releaseTime: '2024-01-03T10:00:00+00:00',
}
const OLD_BETA: GameVersionEntry = {
  id: 'b1.7.3',
  type: 'old_beta',
  releaseTime: '2012-07-13T00:00:00+00:00',
}
const UNKNOWN: GameVersionEntry = {
  id: 'experimental-build',
  type: 'mystery',
  releaseTime: 'not-a-date',
}
const ALL_VERSIONS: GameVersionEntry[] = [RELEASE, SNAPSHOT, OLD_BETA, UNKNOWN]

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

function makeList(
  requestId: number,
  source: DownloadSource = 'mirror',
  versions: GameVersionEntry[] = ALL_VERSIONS,
): GameVersionList {
  return {
    requestId,
    source,
    versions,
    latestRelease: '1.20.4',
    latestSnapshot: '24w01a',
  }
}

function mountView(component: Component): VueWrapper {
  return mount(component, {
    global: { stubs: { teleport: { template: '<div><slot /></div>' } } },
  })
}

async function setupView(options: { hydrated?: boolean } = {}) {
  const [viewModule, downloads, downloadSourceModule, gamesModule, localeModule, dropdownModule, formatModule] =
    await Promise.all([
      import('./DownloadsView.vue'),
      import('../stores/downloads'),
      import('../stores/downloadSource'),
      import('../stores/games'),
      import('../stores/locale'),
      import('../components/Controls/Dropdown.vue'),
      import('../components/downloads/format'),
    ])
  // 既有用例默认已拿到初始 state；hydration 专项用例显式传入 hydrated: false。
  if (options.hydrated !== false) downloads.downloadStateHydrated.value = true
  return {
    view: viewModule.default,
    wrapper: mountView(viewModule.default),
    downloads,
    downloadSourceModule,
    gamesModule,
    localeModule,
    dropdown: dropdownModule.default,
    formatModule,
  }
}

function findButton(wrapper: VueWrapper, label: string) {
  return wrapper.findAll('button').find((button) => button.text().includes(label))
}

beforeEach(() => {
  vi.resetModules()
  localStorage.clear()
  localStorage.setItem('language', 'zh-CN')
  localStorage.setItem('game-path-pref', GAME_PATH)
  localStorage.setItem('download-source', 'mirror')
  external = fakeExternal()
  window.external = external as unknown as Window['external']
})

describe('DownloadsView 下载页', () => {
  it('首次进入默认 mirror 源加载，默认过滤正式版，选择后按契约发起下载', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    expect(h.downloadSourceModule.downloadSource.value).toBe('mirror')
    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
    ])
    expect(h.wrapper.text()).toContain(t('downloads.loading'))

    expect(h.downloads.handleGameVersionList(makeList(1, 'mirror'))).toBe(true)
    await flushPromises()

    expect(h.wrapper.get('[data-filter="release"]').attributes('aria-pressed')).toBe('true')
    expect(h.wrapper.find('[data-version-id="1.20.4"]').exists()).toBe(true)
    expect(h.wrapper.find('[data-version-id="24w01a"]').exists()).toBe(false)

    const releaseRow = h.wrapper.get('[data-version-id="1.20.4"]')
    expect(releaseRow.text()).toContain(t('downloads.typeRelease'))
    expect(releaseRow.text()).toContain(
      h.formatModule.formatReleaseDate(RELEASE.releaseTime, h.localeModule.locale.value),
    )

    const initiallyDisabled = findButton(h.wrapper, t('downloads.install'))
    expect(initiallyDisabled).toBeDefined()
    expect(initiallyDisabled!.attributes('disabled')).toBeDefined()

    await releaseRow.trigger('click')
    expect(h.downloads.selectedDownloadVersionId.value).toBe('1.20.4')
    expect(releaseRow.attributes('aria-pressed')).toBe('true')

    const install = findButton(h.wrapper, t('downloads.install'))
    expect(install).toBeDefined()
    expect(install!.attributes('disabled')).toBeUndefined()
    expect(findButton(h.wrapper, t('downloads.changeDirectory'))!.attributes('disabled')).toBeUndefined()

    await install!.trigger('click')
    await flushPromises()

    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
      { type: 'start-game-download', requestId: 1, versionId: '1.20.4', path: GAME_PATH, source: 'mirror' },
    ])
    expect(h.downloads.pendingStartRequestId.value).toBe(1)
    expect(h.downloads.downloadBusy.value).toBe(true)

    const starting = findButton(h.wrapper, t('downloads.starting'))
    expect(starting).toBeDefined()
    expect(starting!.attributes('disabled')).toBeDefined()
    const lockedFolder = findButton(h.wrapper, t('downloads.changeDirectory'))!
    expect(lockedFolder.attributes('disabled')).toBeDefined()
    expect(lockedFolder.attributes('title')).toBe(t('downloads.directoryLocked'))
    expect(h.wrapper.find('[role="progressbar"]').exists()).toBe(false)
    h.wrapper.unmount()
  })

  it('显示当前游戏目录，并可发出 pick-game-path 请求', async () => {
    const h = await setupView()
    const { t } = h.localeModule
    expect(h.wrapper.text()).toContain(GAME_PATH)

    const browse = findButton(h.wrapper, t('downloads.changeDirectory'))
    expect(browse).toBeDefined()
    await browse!.trigger('click')
    expect(lastSent(external)).toEqual({ type: 'pick-game-path' })

    h.gamesModule.gamePath.value = 'D:/Other/.minecraft'
    await flushPromises()
    expect(h.wrapper.text()).toContain('D:/Other/.minecraft')
    h.wrapper.unmount()
  })

  it('支持全部/快照/旧版筛选、ID 搜索、未知类型原文与搜索空态', async () => {
    const h = await setupView()
    const { t } = h.localeModule
    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()

    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(1)

    await h.wrapper.get('[data-filter="snapshot"]').trigger('click')
    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(1)
    expect(h.wrapper.find('[data-version-id="24w01a"]').exists()).toBe(true)
    expect(h.wrapper.get('[data-filter="snapshot"]').attributes('aria-pressed')).toBe('true')

    await h.wrapper.get('[data-filter="old"]').trigger('click')
    expect(h.wrapper.find('[data-version-id="b1.7.3"]').exists()).toBe(true)
    expect(h.wrapper.get('[data-version-id="b1.7.3"]').text()).toContain(t('downloads.typeOldBeta'))

    await h.wrapper.get('[data-filter="all"]').trigger('click')
    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(4)
    expect(h.wrapper.get('[data-version-id="experimental-build"]').text()).toContain('mystery')

    const search = h.wrapper.get('input[type="text"]')
    await search.setValue('24w')
    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(1)
    expect(h.wrapper.find('[data-version-id="24w01a"]').exists()).toBe(true)

    await search.setValue('does-not-exist')
    await flushPromises()
    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(0)
    expect(h.wrapper.text()).toContain(t('downloads.searchEmpty'))

    const clear = findButton(h.wrapper, t('downloads.clearFilters'))
    expect(clear).toBeDefined()
    await clear!.trigger('click')
    await flushPromises()
    expect(h.wrapper.findAll('[data-version-id]')).toHaveLength(4)
    expect((h.wrapper.get('input[type="text"]').element as HTMLInputElement).value).toBe('')
    h.wrapper.unmount()
  })

  it('已安装版本显示徽标且禁用安装', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    h.gamesModule.games.value = [
      { id: '1.20.4', isVanilla: true, mcVersion: '1.20.4', loader: 'Vanilla', loaderIcon: 'grass' },
    ]
    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()

    const row = h.wrapper.get('[data-version-id="1.20.4"]')
    expect(row.text()).toContain(t('downloads.installed'))
    await row.trigger('click')
    await flushPromises()

    const install = findButton(h.wrapper, t('downloads.install'))
    expect(install).toBeDefined()
    expect(install!.attributes('disabled')).toBeDefined()
    expect(h.wrapper.text()).toContain(t('downloads.installHintInstalled'))

    const before = external.sendMessage.mock.calls.length
    await install!.trigger('click')
    await flushPromises()
    expect(external.sendMessage.mock.calls.length).toBe(before)
    expect(sentMessages(external).some((message) => message.type === 'start-game-download')).toBe(false)
    h.wrapper.unmount()
  })

  it('初始 state 未到时禁用安装/切目录并展示同步状态；state 恢复旧 active 后可取消并以递增 requestId 重新开始', async () => {
    const h = await setupView({ hydrated: false })
    const { t } = h.localeModule

    expect(sentMessages(external)).toEqual([
      { type: 'list-game-versions', requestId: 1, source: 'mirror' },
    ])
    expect(h.downloads.downloadStateHydrated.value).toBe(false)
    expect(h.wrapper.text()).toContain(t('downloads.hydratingTitle'))
    expect(h.wrapper.text()).toContain(t('downloads.hydratingHint'))

    const changeDirectory = findButton(h.wrapper, t('downloads.changeDirectory'))!
    expect(changeDirectory.attributes('disabled')).toBeDefined()
    expect(changeDirectory.attributes('title')).toBe(t('downloads.installHintHydrating'))
    await changeDirectory.trigger('click')
    expect(sentMessages(external)).toHaveLength(1)

    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()
    await h.wrapper.get('[data-version-id="1.20.4"]').trigger('click')
    await flushPromises()

    let install = findButton(h.wrapper, t('downloads.install'))!
    expect(install.attributes('disabled')).toBeDefined()
    expect(h.wrapper.text()).toContain(t('downloads.installHintHydrating'))
    await install.trigger('click')
    await flushPromises()
    expect(sentMessages(external)).toHaveLength(1)

    // 初始 state 到达：恢复旧 job 的 active（requestId 5），之后 start 应从 6 开始。
    expect(h.downloads.handleGameDownloadState({
      active: {
        requestId: 5,
        jobId: 'old-job',
        versionId: '1.20.4',
        path: GAME_PATH,
        phase: 'download',
        completedBytes: 50,
        totalBytes: 100,
        filesDone: 1,
        filesTotal: 2,
        speedBytesPerSecond: 10,
      },
      lastTerminal: null,
    })).toBe(true)
    await flushPromises()
    expect(h.downloads.downloadStateHydrated.value).toBe(true)
    expect(h.wrapper.get('[role="progressbar"]').attributes('aria-valuenow')).toBe('50')
    expect(h.wrapper.text()).toContain(t('downloads.activeTitle'))
    expect(h.wrapper.text()).not.toContain(t('downloads.hydratingTitle'))

    const cancel = findButton(h.wrapper, t('downloads.cancel'))!
    expect(cancel).toBeDefined()
    await cancel.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({ type: 'cancel-game-download', jobId: 'old-job' })
    expect(h.downloads.handleGameDownloadCancelled({
      requestId: 5,
      jobId: 'old-job',
      versionId: '1.20.4',
      path: GAME_PATH,
    })).toBe(true)
    await flushPromises()

    install = findButton(h.wrapper, t('downloads.install'))!
    expect(install).toBeDefined()
    expect(install.attributes('disabled')).toBeUndefined()
    await install.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 6,
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    expect(h.downloads.pendingStartRequestId.value).toBe(6)
    h.wrapper.unmount()
  })

  it('active 展示可访问进度、可取消且切页返回仍保留任务', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()
    await h.wrapper.get('[data-version-id="1.20.4"]').trigger('click')
    await findButton(h.wrapper, t('downloads.install'))!.trigger('click')
    await flushPromises()

    expect(h.downloads.handleGameDownloadStarted({
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })).toBe(true)
    await flushPromises()

    let progressbar = h.wrapper.get('[role="progressbar"]')
    expect(progressbar.attributes('aria-valuemin')).toBe('0')
    expect(progressbar.attributes('aria-valuemax')).toBe('100')
    expect(progressbar.attributes('aria-valuenow')).toBeUndefined()
    expect(progressbar.attributes('aria-valuetext')).toBe(t('downloads.unknownTotal'))
    expect(h.wrapper.text()).toContain(t('downloads.phaseMetadata'))
    expect(h.wrapper.text()).toContain(t('downloads.activeTitle'))

    expect(h.downloads.handleGameDownloadProgress({
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
      phase: 'download',
      completedBytes: 524288,
      totalBytes: 1048576,
      filesDone: 3,
      filesTotal: 8,
      speedBytesPerSecond: 262144,
    })).toBe(true)
    await flushPromises()

    progressbar = h.wrapper.get('[role="progressbar"]')
    expect(progressbar.attributes('aria-valuemin')).toBe('0')
    expect(progressbar.attributes('aria-valuemax')).toBe('1048576')
    expect(progressbar.attributes('aria-valuenow')).toBe('524288')
    expect(progressbar.attributes('aria-valuetext')).toBe('50%')

    const activeText = h.wrapper.text()
    expect(activeText).toContain('50%')
    expect(activeText).toContain(t('downloads.filesCount', { done: 3, total: 8 }))
    expect(activeText).toContain(t('downloads.speed', { speed: h.formatModule.formatBytes(262144, 'zh-CN') }))
    expect(activeText).toContain(t('downloads.phaseDownload'))

    const cancel = findButton(h.wrapper, t('downloads.cancel'))
    expect(cancel).toBeDefined()
    await cancel!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({ type: 'cancel-game-download', jobId: 'job-1' })

    const cancelling = findButton(h.wrapper, t('downloads.cancelling'))
    expect(cancelling).toBeDefined()
    expect(cancelling!.attributes('disabled')).toBeDefined()
    const cancelCount = () => sentMessages(external).filter((message) => message.type === 'cancel-game-download').length
    expect(cancelCount()).toBe(1)
    await cancelling!.trigger('click')
    expect(cancelCount()).toBe(1)

    // 切走再回来：不应重复请求列表，active 任务和列表仍在。
    const beforeRemount = external.sendMessage.mock.calls.length
    h.wrapper.unmount()
    const remounted = mountView(h.view)
    await flushPromises()
    expect(external.sendMessage.mock.calls.length).toBe(beforeRemount)
    expect(remounted.find('[role="progressbar"]').exists()).toBe(true)
    expect(remounted.text()).toContain('50%')
    expect(remounted.find('[data-version-id="1.20.4"]').exists()).toBe(true)

    expect(h.downloads.handleGameDownloadCancelled({
      requestId: 1,
      jobId: 'job-1',
      versionId: '1.20.4',
      path: GAME_PATH,
    })).toBe(true)
    await flushPromises()
    expect(h.downloads.activeDownload.value).toBeNull()
    expect(h.downloads.lastDownloadTerminal.value?.kind).toBe('cancelled')
    expect(remounted.find('[role="progressbar"]').exists()).toBe(false)
    expect(remounted.text()).toContain(t('downloads.cancelledTitle'))
    expect(remounted.text()).toContain(GAME_PATH)

    const dismiss = findButton(remounted, t('downloads.dismiss'))
    expect(dismiss).toBeDefined()
    await dismiss!.trigger('click')
    await flushPromises()
    expect(h.downloads.lastDownloadTerminal.value).toBeNull()
    expect(remounted.text()).toContain(t('downloads.idleTitle'))
    remounted.unmount()
  })

  it('预检失败显示后端 message/code，重试用新的 requestId 且不重复发送', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()
    await h.wrapper.get('[data-version-id="1.20.4"]').trigger('click')
    await findButton(h.wrapper, t('downloads.install'))!.trigger('click')
    await flushPromises()

    expect(h.downloads.handleGameDownloadFailed({
      requestId: 1,
      jobId: null,
      versionId: '1.20.4',
      path: GAME_PATH,
      code: 'invalid-path',
      message: '目标目录无效，请重新选择目录。',
    })).toBe(true)
    await flushPromises()

    expect(h.downloads.activeDownload.value).toBeNull()
    expect(h.downloads.pendingStartRequestId.value).toBeNull()
    expect(h.downloads.lastDownloadTerminal.value?.kind).toBe('failed')
    expect(h.wrapper.find('[role="alert"]').exists()).toBe(true)
    expect(h.wrapper.text()).toContain('目标目录无效，请重新选择目录。')
    expect(h.wrapper.text()).toContain(t('downloads.errorCode', { code: 'invalid-path' }))

    const retry = findButton(h.wrapper, t('downloads.retryDownload'))
    expect(retry).toBeDefined()
    expect(retry!.attributes('disabled')).toBeUndefined()
    await retry!.trigger('click')
    await flushPromises()

    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 2,
      versionId: '1.20.4',
      path: GAME_PATH,
      source: 'mirror',
    })
    expect(h.downloads.pendingStartRequestId.value).toBe(2)
    expect(h.downloads.lastDownloadTerminal.value).toBeNull()
    expect(h.wrapper.text()).toContain(t('downloads.pendingTitle'))
    expect(findButton(h.wrapper, t('downloads.retryDownload'))).toBeUndefined()

    const starts = sentMessages(external).filter((message) => message.type === 'start-game-download')
    expect(starts).toHaveLength(2)
    await flushPromises()
    expect(sentMessages(external).filter((message) => message.type === 'start-game-download')).toHaveLength(2)
    h.wrapper.unmount()
  })

  it('列表加载错误显示 message/code，重试后忽略旧 requestId 的迟到响应', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    expect(h.downloads.handleGameVersionListError({
      requestId: 1,
      code: 'network',
      message: '无法连接版本列表服务',
    })).toBe(true)
    await flushPromises()

    expect(h.wrapper.find('[role="alert"]').exists()).toBe(true)
    expect(h.wrapper.text()).toContain('无法连接版本列表服务')
    expect(h.wrapper.text()).toContain(t('downloads.errorCode', { code: 'network' }))

    const retry = findButton(h.wrapper, t('downloads.retry'))
    expect(retry).toBeDefined()
    await retry!.trigger('click')
    await flushPromises()

    expect(lastSent(external)).toEqual({ type: 'list-game-versions', requestId: 2, source: 'mirror' })
    expect(h.downloads.gameVersionsLoading.value).toBe(true)
    expect(h.wrapper.text()).toContain(t('downloads.loading'))

    expect(h.downloads.handleGameVersionList(makeList(1, 'mirror'))).toBe(false)
    await flushPromises()
    expect(h.downloads.gameVersions.value).toHaveLength(0)
    expect(h.wrapper.text()).toContain(t('downloads.loading'))

    expect(h.downloads.handleGameVersionList(makeList(2, 'mirror'))).toBe(true)
    await flushPromises()
    expect(h.wrapper.find('[data-version-id="1.20.4"]').exists()).toBe(true)
    h.wrapper.unmount()
  })

  it('空结果有提示并可重试', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    h.downloads.handleGameVersionList({
      requestId: 1,
      source: 'mirror',
      versions: [],
      latestRelease: '',
      latestSnapshot: '',
    })
    await flushPromises()
    expect(h.wrapper.text()).toContain(t('downloads.empty'))

    const retry = findButton(h.wrapper, t('downloads.retry'))
    expect(retry).toBeDefined()
    await retry!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({ type: 'list-game-versions', requestId: 2, source: 'mirror' })
    h.wrapper.unmount()
  })

  it('下载源 Dropdown 绑定 store 标签，切换后重新加载且 start 使用新 source', async () => {
    const h = await setupView()
    const { t } = h.localeModule

    h.downloads.handleGameVersionList(makeList(1, 'mirror'))
    await flushPromises()

    const dropdown = h.wrapper.findComponent(h.dropdown)
    expect(dropdown.exists()).toBe(true)
    expect(dropdown.props('modelValue')).toBe('mirror')
    expect(dropdown.props('ariaLabel')).toBe(t('downloads.sourceLabel'))
    expect(dropdown.props('options')).toEqual([
      { value: 'mirror', label: t('settings.downloadSourceMirror') },
      { value: 'official-first', label: t('settings.downloadSourceOfficialFirst') },
      { value: 'official', label: t('settings.downloadSourceOfficial') },
    ])

    dropdown.vm.$emit('update:modelValue', 'official')
    await flushPromises()

    expect(h.downloadSourceModule.downloadSource.value).toBe('official')
    expect(lastSent(external)).toEqual({ type: 'list-game-versions', requestId: 2, source: 'official' })
    expect(h.downloads.gameVersions.value).toHaveLength(0)
    expect(h.downloads.gameVersionsLoading.value).toBe(true)

    h.downloads.handleGameVersionList({
      requestId: 2,
      source: 'official',
      versions: [{ id: '1.21', type: 'release', releaseTime: '2024-06-13T00:00:00+00:00' }],
      latestRelease: '1.21',
      latestSnapshot: '',
    })
    await flushPromises()

    await h.wrapper.get('[data-version-id="1.21"]').trigger('click')
    await findButton(h.wrapper, t('downloads.install'))!.trigger('click')
    await flushPromises()
    expect(lastSent(external)).toEqual({
      type: 'start-game-download',
      requestId: 1,
      versionId: '1.21',
      path: GAME_PATH,
      source: 'official',
    })
    h.wrapper.unmount()
  })
})
