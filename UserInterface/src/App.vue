<script setup lang="ts">
import { onMounted, watch } from 'vue'
import { sendNative, onNativeMessage } from './native'
import { isSameGameDirectory } from './components/downloads/format'
import { javaList, selectedJava, scanning, hasScanned, games, scanningGames, gamePath, accounts, notification, accountBusy, selectedGame, selectedAccount, launching, gameRunning, launchStage, downloadSource } from './stores/store'
// 国际化：当前语言（后端错误消息随语言同步）
import { locale } from './stores/locale'
import {
  handleGameDownloadCancelled,
  handleGameDownloadCompleted,
  handleGameDownloadFailed,
  handleGameDownloadProgress,
  handleGameDownloadStarted,
  handleGameDownloadState,
  handleGameVersionList,
  handleGameVersionListError,
  requestDownloadState,
} from './stores/downloads'
import TitleBar from './components/Controls/TitleBar.vue';
import Notification from './components/Controls/Notification.vue';
import Toast from './components/Controls/Toast.vue';

// 语言变化时同步给 C# 后端（错误/提示消息语言即时一致）
watch(locale, (v) => sendNative('set-language', { language: v }))

// 下载源偏好变化时同步给 C# 后端（控制 DownloadManager.IsEnableMirror 镜像开关）
watch(downloadSource, (v) => sendNative('set-download-source', { source: v }))

onMounted(async () => {
  onNativeMessage('java-list', (payload) => {
    javaList.value = payload.javas ?? []
    scanning.value = false
    hasScanned.value = true
    // 仅在当前选择失效时回退：持久化的路径仍存在则保留，否则回退自动选择/清空
    if (javaList.value.length === 0) {
      selectedJava.value = ''
    } else if (!javaList.value.some(j => j.path === selectedJava.value)) {
      selectedJava.value = '__auto__'
    }
  })

  onNativeMessage('java-error', () => {
    scanning.value = false
    hasScanned.value = true
  })

  // 游戏来源目录选择结果：在应用层常驻监听，
  // 即使用户选择目录时已切离游戏页（原生对话框为异步），结果也不会被静默丢弃
  onNativeMessage('game-path-selected', (payload) => {
    const p = payload.path
    if (!p) return
    gamePath.value = p // 持久化由 stores/games.ts 的 watch 负责（存储不可用时安全降级）
    // 与游戏页「刷新」行为一致：清空旧列表后触发重新扫描
    scanningGames.value = true
    games.value = []
    sendNative('scan-games', { path: p })
  })

  onNativeMessage('game-list', (payload) => {
    games.value = payload.games ?? []
    scanningGames.value = false
    if (payload.path) gamePath.value = payload.path
    // 自动选择：优先恢复 localStorage 中的选中项，不存在则选第一个
    if (!games.value.some(g => g.id === selectedGame.value))
      selectedGame.value = games.value[0]?.id || ''
  })

  onNativeMessage('account-list', (payload) => {
    accounts.value = payload.accounts ?? []
    accountBusy.value = false
    // 自动选择：优先恢复 localStorage 中的选中项，不存在则选第一个
    if (!accounts.value.some(a => a.uuid === selectedAccount.value))
      selectedAccount.value = accounts.value[0]?.uuid || ''
  })

  onNativeMessage('account-error', (payload) => {
    notification.value = payload.message ?? ''
    accountBusy.value = false
  })

  onNativeMessage('game-error', (payload) => {
    notification.value = payload.message ?? ''
    launching.value = false
    launchStage.value = null
  })

  onNativeMessage('launch-progress', (payload) => {
    launchStage.value = payload.stage
  })

  onNativeMessage('launch-warning', (payload) => {
    // 非阻断警告（如 Java 版本过低）：仅提示，不影响启动流程
    notification.value = payload.message ?? ''
  })

  onNativeMessage('crash-analysis', (payload) => {
    notification.value = payload.message ?? ''
  })

  onNativeMessage('game-launched', () => {
    launching.value = false
    launchStage.value = null
    gameRunning.value = true
  })

  onNativeMessage('game-exited', () => {
    launching.value = false
    launchStage.value = null
    gameRunning.value = false
  })

  // 游戏下载：版本列表与任务消息统一归并到 stores/downloads。
  onNativeMessage('game-version-list', (payload) => {
    handleGameVersionList(payload)
  })

  onNativeMessage('game-version-list-error', (payload) => {
    handleGameVersionListError(payload)
  })

  onNativeMessage('game-download-started', (payload) => {
    handleGameDownloadStarted(payload)
  })

  onNativeMessage('game-download-progress', (payload) => {
    handleGameDownloadProgress(payload)
  })

  onNativeMessage('game-download-completed', (payload) => {
    const accepted = handleGameDownloadCompleted(payload)
    // 只刷新当前游戏目录：按归一化路径比较（尾部分隔符、斜杠方向、Windows 大小写），
    // 不同时不能覆盖 gamePath，也不发送扫描。
    if (accepted && isSameGameDirectory(payload.path, gamePath.value)) {
      scanningGames.value = true
      sendNative('scan-games', { path: gamePath.value })
    }
  })

  onNativeMessage('game-download-failed', (payload) => {
    handleGameDownloadFailed(payload)
  })

  onNativeMessage('game-download-cancelled', (payload) => {
    handleGameDownloadCancelled(payload)
  })

  onNativeMessage('game-download-state', (payload) => {
    handleGameDownloadState(payload)
  })

  scanning.value = true
  // 等两帧再发消息：后端收到首条消息才把窗口从屏幕外移回中央，
  // 早于首帧显示会露出 WebView2 首帧之前的不透明黑底（实测约 1.5 秒）
  await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)))
  // 先把当前语言同步给后端，再发起扫描（保证后端错误消息语言一致）
  sendNative('set-language', { language: locale.value })
  // 同步下载源偏好（镜像/官方开关）
  sendNative('set-download-source', { source: downloadSource.value })
  sendNative('scan-java')
  sendNative('scan-games', { path: gamePath.value })
  sendNative('list-accounts')
  // 补全可能仍在进行的下载任务与最近终态（应用重启/页面重新加载后）
  requestDownloadState()
})
</script>

<template>
  <div class="w-218.5 h-131 flex justify-center items-center">
    <div
      class="flex flex-col w-212.5 h-125 bg-linear-to-br from-deci-bg-start to-deci-bg-end rounded-lg shadow-deci-window overflow-hidden relative"
      id="main-card">
      <TitleBar />
      <!-- vue-router 5：<router-view> 不能直接放在 <transition> 内，
           必须通过 v-slot 取出组件再由 <component> 渲染（否则路由切换动画失效并告警） -->
      <RouterView v-slot="{ Component }">
        <Transition mode="out-in"
          enter-active-class="animate__animated animate__fadeIn deci-page-enter"
          leave-active-class="animate__animated animate__fadeOut deci-page-leave">
          <component :is="Component" :key="$route.matched[0]?.name"
            class="grow p-3 rounded-b-lg overflow-y-auto scroll-smooth" />
        </Transition>
      </RouterView>
      <Notification />
      <Toast />
    </div>
  </div>
</template>
