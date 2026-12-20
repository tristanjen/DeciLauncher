<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { CircleCheck, CircleX, Download, HardDriveDownload, LoaderCircle, RotateCcw, TriangleAlert, X } from '@lucide/vue'
import Card from '../Controls/Card.vue'
import DefaultButton from '../Controls/DefaultButton.vue'
import PrimaryButton from '../Controls/PrimaryButton.vue'
import { t, locale } from '../../stores/locale'
import { downloadSource } from '../../stores/downloadSource'
import { gamePath, games } from '../../stores/games'
import {
  activeDownload,
  cancelGameDownload,
  dismissTerminal,
  downloadBusy,
  downloadStateHydrated,
  lastDownloadTerminal,
  pendingStartRequestId,
  selectedDownloadVersionId,
  startGameDownload,
} from '../../stores/downloads'
import { formatBytes } from './format'

const active = computed(() => activeDownload.value)
const terminal = computed(() => lastDownloadTerminal.value)
const pending = computed(() => pendingStartRequestId.value !== null)

const totalKnown = computed(() => active.value !== null && active.value.totalBytes > 0)
const progressPercent = computed(() => {
  const download = active.value
  if (!download || download.totalBytes <= 0) return null
  return Math.min(100, Math.max(0, Math.round((download.completedBytes / download.totalBytes) * 100)))
})
const ariaValueNow = computed(() => {
  const download = active.value
  if (!download || download.totalBytes <= 0) return undefined
  return Math.min(Math.max(download.completedBytes, 0), download.totalBytes)
})
const percentText = computed(() =>
  progressPercent.value === null ? t('downloads.unknownTotal') : `${progressPercent.value}%`
)
const bytesText = computed(() => {
  const download = active.value
  if (!download) return ''
  if (download.totalBytes > 0) {
    return `${formatBytes(download.completedBytes, locale.value)} / ${formatBytes(download.totalBytes, locale.value)}`
  }
  return `${formatBytes(download.completedBytes, locale.value)} · ${t('downloads.unknownTotal')}`
})
const filesText = computed(() => {
  const download = active.value
  if (!download) return ''
  return t('downloads.filesCount', { done: download.filesDone, total: download.filesTotal })
})
const speedText = computed(() => {
  const download = active.value
  if (!download) return ''
  return t('downloads.speed', { speed: formatBytes(download.speedBytesPerSecond, locale.value) })
})
const phaseText = computed(() => {
  const phase = active.value?.phase
  if (phase === 'metadata') return t('downloads.phaseMetadata')
  if (phase === 'download') return t('downloads.phaseDownload')
  if (phase === 'commit') return t('downloads.phaseCommit')
  return phase ?? ''
})

const terminalVersionId = computed(() => terminal.value?.versionId ?? '')
const terminalPath = computed(() => terminal.value?.path ?? '')
const terminalMessage = computed(() => {
  if (terminal.value?.kind !== 'failed') return ''
  return terminal.value.message || t('downloads.unknownError')
})
const terminalCode = computed(() => {
  if (terminal.value?.kind !== 'failed') return ''
  return t('downloads.errorCode', { code: terminal.value.code })
})

// 取消只需发一次：直到终态到来前禁用按钮，避免重复请求。
const cancelRequested = ref(false)
watch(
  () => activeDownload.value?.jobId,
  () => { cancelRequested.value = false },
)
function onCancel() {
  if (cancelRequested.value || !activeDownload.value) return
  cancelRequested.value = true
  if (!cancelGameDownload()) cancelRequested.value = false
}

// 重试/重新下载使用当前选择；若选择为空则回退到失败终态里的版本。
const retryVersionId = computed(() => {
  const current = terminal.value
  if (!current) return ''
  if (current.kind === 'completed') return selectedDownloadVersionId.value
  return selectedDownloadVersionId.value || current.versionId
})
const retryBlockedReason = computed(() => {
  if (!downloadStateHydrated.value) return t('downloads.installHintHydrating')
  if (downloadBusy.value) return t('downloads.installHintBusy')
  if (!gamePath.value) return t('downloads.installHintNoDirectory')
  if (!retryVersionId.value) return t('downloads.installHintSelect')
  if (games.value.some((game) => game.id === retryVersionId.value)) return t('downloads.installHintInstalled')
  return ''
})
const canRetry = computed(() => retryBlockedReason.value === '' && retryVersionId.value !== '')
function onRetry() {
  if (!canRetry.value) return
  startGameDownload(retryVersionId.value, gamePath.value, downloadSource.value)
}
</script>

<template>
  <Card
    padding="p-4"
    class="flex h-full min-h-0 flex-col gap-3 overflow-y-auto"
    role="region"
    :aria-label="t('downloads.panelTitle')"
  >
    <div class="flex items-center gap-2">
      <span class="flex size-8 shrink-0 items-center justify-center rounded-lg bg-deci-soft text-deci-primary-active">
        <Download :size="16" aria-hidden="true" />
      </span>
      <div class="min-w-0">
        <h2 class="text-sm font-semibold text-deci-text">{{ t('downloads.panelTitle') }}</h2>
        <p class="text-xs text-gray-500">{{ t('downloads.panelSubtitle') }}</p>
      </div>
    </div>

    <!-- 进行中 -->
    <div v-if="active" class="flex flex-col gap-3">
      <div class="flex items-center gap-2 text-sm font-medium text-deci-text">
        <LoaderCircle :size="15" class="shrink-0 animate-spin text-deci-primary" aria-hidden="true" />
        <span>{{ t('downloads.activeTitle') }}</span>
      </div>

      <div class="flex flex-col gap-1 text-xs">
        <div class="flex items-center justify-between gap-2">
          <span class="shrink-0 text-gray-500">{{ t('downloads.versionLabel') }}</span>
          <span class="min-w-0 truncate font-mono font-medium text-deci-text" :title="active.versionId">{{ active.versionId }}</span>
        </div>
        <div class="flex items-center justify-between gap-2">
          <span class="shrink-0 text-gray-500">{{ t('downloads.phaseLabel') }}</span>
          <span class="min-w-0 truncate text-right">{{ phaseText }}</span>
        </div>
      </div>

      <div class="flex flex-col gap-1.5">
        <div class="flex items-center justify-between gap-2 text-xs">
          <span class="text-gray-500">{{ t('downloads.progressLabel') }}</span>
          <span class="font-medium tabular-nums text-deci-text">{{ percentText }}</span>
        </div>
        <div
          role="progressbar"
          :aria-label="t('downloads.progressLabel')"
          aria-valuemin="0"
          :aria-valuemax="totalKnown ? active.totalBytes : 100"
          :aria-valuenow="ariaValueNow"
          :aria-valuetext="percentText"
          class="h-2.5 w-full overflow-hidden rounded-full bg-deci-soft"
        >
          <div
            v-if="progressPercent !== null"
            class="h-full rounded-full bg-deci-primary transition-[width] duration-200 ease-out"
            :style="{ width: `${progressPercent}%` }"
          />
          <div v-else class="h-full w-1/3 animate-pulse rounded-full bg-deci-primary" />
        </div>
        <div class="flex items-center justify-between gap-2 text-xs tabular-nums text-gray-600">
          <span>{{ bytesText }}</span>
          <span class="shrink-0">{{ filesText }}</span>
        </div>
        <div class="text-xs tabular-nums text-gray-600">{{ speedText }}</div>
      </div>

      <div class="flex items-start gap-2 text-xs">
        <span class="shrink-0 text-gray-500">{{ t('downloads.pathLabel') }}</span>
        <span class="min-w-0 flex-1 break-all text-right text-gray-600">{{ active.path }}</span>
      </div>

      <PrimaryButton variant="danger" class="w-full" :disabled="cancelRequested" @click="onCancel">
        <LoaderCircle v-if="cancelRequested" :size="14" class="animate-spin" aria-hidden="true" />
        <X v-else :size="14" aria-hidden="true" />
        {{ cancelRequested ? t('downloads.cancelling') : t('downloads.cancel') }}
      </PrimaryButton>
    </div>

    <!-- 已发出 start，等待 started 确认 -->
    <div v-else-if="pending" class="flex flex-1 flex-col items-center justify-center gap-2 py-6 text-center" role="status">
      <LoaderCircle :size="24" class="animate-spin text-deci-primary" aria-hidden="true" />
      <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.pendingTitle') }}</h3>
      <p class="max-w-56 text-xs leading-relaxed text-gray-600">{{ t('downloads.pendingHint') }}</p>
    </div>

    <!-- 最近终态 -->
    <div v-else-if="terminal" class="flex flex-col gap-3" aria-live="polite">
      <template v-if="terminal.kind === 'completed'">
        <div class="flex flex-col items-center gap-2 py-2 text-center">
          <span class="flex size-12 items-center justify-center rounded-full bg-deci-soft text-deci-primary-active">
            <CircleCheck :size="24" aria-hidden="true" />
          </span>
          <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.completedTitle') }}</h3>
          <p class="text-xs leading-relaxed text-gray-600">{{ t('downloads.completedHint') }}</p>
        </div>
      </template>
      <template v-else-if="terminal.kind === 'failed'">
        <div class="flex flex-col items-center gap-2 py-1 text-center">
          <span class="flex size-12 items-center justify-center rounded-full bg-deci-danger/10 text-deci-danger">
            <TriangleAlert :size="24" aria-hidden="true" />
          </span>
          <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.failedTitle') }}</h3>
          <p class="text-xs leading-relaxed text-gray-600">{{ t('downloads.failedHint') }}</p>
        </div>
        <div role="alert" class="break-words rounded-lg border border-deci-danger-border bg-deci-danger/5 p-2.5 text-xs leading-relaxed text-deci-danger">
          <p class="break-words whitespace-pre-wrap">{{ terminalMessage }}</p>
          <p class="mt-1 font-mono text-xs text-deci-danger/80">{{ terminalCode }}</p>
        </div>
      </template>
      <template v-else>
        <div class="flex flex-col items-center gap-2 py-2 text-center">
          <span class="flex size-12 items-center justify-center rounded-full bg-deci-soft text-deci-primary-active">
            <CircleX :size="24" aria-hidden="true" />
          </span>
          <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.cancelledTitle') }}</h3>
          <p class="text-xs leading-relaxed text-gray-600">{{ t('downloads.cancelledHint') }}</p>
        </div>
      </template>

      <dl class="rounded-lg border border-deci-border/60 bg-white/30 p-2.5 text-xs">
        <div class="flex items-start gap-2">
          <dt class="shrink-0 text-gray-500">{{ t('downloads.versionLabel') }}</dt>
          <dd class="min-w-0 flex-1 break-all text-right font-mono text-deci-text">{{ terminalVersionId }}</dd>
        </div>
        <div class="mt-1.5 flex items-start gap-2">
          <dt class="shrink-0 text-gray-500">{{ t('downloads.pathLabel') }}</dt>
          <dd class="min-w-0 flex-1 break-all text-right text-gray-600">{{ terminalPath }}</dd>
        </div>
      </dl>

      <DefaultButton v-if="terminal.kind === 'completed'" class="w-full" @click="dismissTerminal">
        <X :size="14" aria-hidden="true" />
        {{ t('downloads.dismiss') }}
      </DefaultButton>
      <div v-else class="flex flex-col gap-2">
        <p v-if="!canRetry" class="text-xs leading-relaxed text-gray-600">
          {{ retryBlockedReason || t('downloads.retryUnavailable') }}
        </p>
        <div class="flex gap-2">
          <PrimaryButton class="flex-1" :disabled="!canRetry" @click="onRetry">
            <RotateCcw :size="14" aria-hidden="true" />
            {{ terminal.kind === 'cancelled' ? t('downloads.redownload') : t('downloads.retryDownload') }}
          </PrimaryButton>
          <DefaultButton @click="dismissTerminal">
            <X :size="14" aria-hidden="true" />
            {{ t('downloads.dismiss') }}
          </DefaultButton>
        </div>
      </div>
    </div>

    <!-- 首次 get-game-download-state 尚未返回：同步期间不允许开始新下载 -->
    <div v-else-if="!downloadStateHydrated" class="flex flex-1 flex-col items-center justify-center gap-2 py-4 text-center" role="status">
      <LoaderCircle :size="24" class="animate-spin text-deci-primary" aria-hidden="true" />
      <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.hydratingTitle') }}</h3>
      <p class="max-w-56 text-xs leading-relaxed text-gray-600">{{ t('downloads.hydratingHint') }}</p>
    </div>

    <!-- 空闲：尚未开始任何下载 -->
    <div v-else class="flex flex-1 flex-col items-center justify-center gap-2 py-4 text-center">
      <span class="flex size-12 items-center justify-center rounded-full bg-deci-soft text-deci-primary-active">
        <HardDriveDownload :size="24" aria-hidden="true" />
      </span>
      <h3 class="text-sm font-semibold text-deci-text">{{ t('downloads.idleTitle') }}</h3>
      <p class="max-w-56 text-xs leading-relaxed text-gray-600">{{ t('downloads.idleHint') }}</p>
      <p
        v-if="selectedDownloadVersionId"
        class="max-w-full truncate rounded-full bg-deci-chip px-2 py-0.5 text-xs text-deci-primary-active"
        :title="selectedDownloadVersionId"
      >
        {{ t('downloads.selectedVersion', { version: selectedDownloadVersionId }) }}
      </p>
    </div>
  </Card>
</template>
