<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Check, CircleAlert, Download, FolderOpen, HardDriveDownload, LoaderCircle, PackageOpen, RefreshCw, Search, X } from '@lucide/vue'
import Card from '../components/Controls/Card.vue'
import DefaultButton from '../components/Controls/DefaultButton.vue'
import Dropdown, { type DropdownOption } from '../components/Controls/Dropdown.vue'
import PrimaryButton from '../components/Controls/PrimaryButton.vue'
import DownloadPanel from '../components/downloads/DownloadPanel.vue'
import { formatReleaseDate } from '../components/downloads/format'
import { sendNative } from '../native'
import type { GameVersionEntry } from '../messages'
import { locale, t } from '../stores/locale'
import { downloadSource, type DownloadSource } from '../stores/downloadSource'
import { gamePath, games } from '../stores/games'
import {
  downloadBusy,
  downloadStateHydrated,
  ensureGameVersions,
  gameVersions,
  gameVersionsError,
  gameVersionsLoading,
  latestRelease,
  latestSnapshot,
  loadGameVersions,
  pendingStartRequestId,
  selectedDownloadVersionId,
  startGameDownload,
} from '../stores/downloads'

type VersionFilter = 'all' | 'release' | 'snapshot' | 'old'

const activeFilter = ref<VersionFilter>('release')
const searchQuery = ref('')

const filterOptions = computed<{ value: VersionFilter; label: string }[]>(() => [
  { value: 'all', label: t('downloads.filterAll') },
  { value: 'release', label: t('downloads.typeRelease') },
  { value: 'snapshot', label: t('downloads.typeSnapshot') },
  { value: 'old', label: t('downloads.filterOld') },
])

const sourceOptions = computed<DropdownOption[]>(() => [
  { value: 'mirror', label: t('settings.downloadSourceMirror') },
  { value: 'official-first', label: t('settings.downloadSourceOfficialFirst') },
  { value: 'official', label: t('settings.downloadSourceOfficial') },
])

const normalizedSearch = computed(() => searchQuery.value.trim().toLowerCase())
const filteredVersions = computed(() =>
  gameVersions.value.filter(
    (version) =>
      matchesFilter(version) &&
      (normalizedSearch.value === '' || version.id.toLowerCase().includes(normalizedSearch.value)),
  ),
)

const installedIds = computed(() => new Set(games.value.map((game) => game.id)))
const selectedVersion = computed(
  () => gameVersions.value.find((version) => version.id === selectedDownloadVersionId.value) ?? null,
)
const pendingStart = computed(() => pendingStartRequestId.value !== null)

// 初始状态同步完成前禁止开始新下载（避免 requestId 与旧快照撞号）；
// 之后只有下载在途、无目录、未选版本或已安装时才阻止安装。
const installHint = computed(() => {
  if (!downloadStateHydrated.value) return t('downloads.installHintHydrating')
  if (downloadBusy.value) return t('downloads.installHintBusy')
  if (!gamePath.value) return t('downloads.installHintNoDirectory')
  if (!selectedVersion.value) return t('downloads.installHintSelect')
  if (isInstalled(selectedVersion.value.id)) return t('downloads.installHintInstalled')
  return ''
})
const installDisabled = computed(() => installHint.value !== '')
const showCount = computed(
  () => !gameVersionsLoading.value && gameVersionsError.value === null && gameVersions.value.length > 0,
)

function normalizedType(type: string): string {
  return type.trim().toLowerCase()
}

function typeLabel(type: string): string {
  const normalized = normalizedType(type)
  if (normalized === 'release') return t('downloads.typeRelease')
  if (normalized === 'snapshot') return t('downloads.typeSnapshot')
  if (normalized === 'old_beta' || normalized === 'old-beta') return t('downloads.typeOldBeta')
  if (normalized === 'old_alpha' || normalized === 'old-alpha') return t('downloads.typeOldAlpha')
  return type
}

function matchesFilter(version: GameVersionEntry): boolean {
  if (activeFilter.value === 'all') return true
  const type = normalizedType(version.type)
  if (activeFilter.value === 'release') return type === 'release'
  if (activeFilter.value === 'snapshot') return type === 'snapshot'
  return type.startsWith('old')
}

function isSelected(id: string): boolean {
  return selectedDownloadVersionId.value === id
}

function isInstalled(id: string): boolean {
  return installedIds.value.has(id)
}

function isLatest(version: GameVersionEntry): boolean {
  return (
    (latestRelease.value !== '' && version.id === latestRelease.value) ||
    (latestSnapshot.value !== '' && version.id === latestSnapshot.value)
  )
}

function formatDate(value: string): string {
  return formatReleaseDate(value, locale.value)
}

function onSelectVersion(id: string): void {
  selectedDownloadVersionId.value = id
}

function onFilterChange(filter: VersionFilter): void {
  activeFilter.value = filter
}

function clearFilters(): void {
  activeFilter.value = 'all'
  searchQuery.value = ''
}

function onRefresh(): void {
  if (gameVersionsLoading.value) return
  loadGameVersions()
}

function onBrowse(): void {
  if (downloadBusy.value || !downloadStateHydrated.value) return
  sendNative('pick-game-path')
}

function isDownloadSource(value: string): value is DownloadSource {
  return value === 'mirror' || value === 'official-first' || value === 'official'
}

function onSourceChange(value: string): void {
  if (!isDownloadSource(value) || value === downloadSource.value) return
  // 下载源 store 的 watch 会在已加载过列表时自动重新加载（并丢弃旧请求的响应）。
  downloadSource.value = value
}

function onInstall(): void {
  const version = selectedVersion.value
  if (installDisabled.value || !version) return
  startGameDownload(version.id, gamePath.value, downloadSource.value)
}

onMounted(() => {
  ensureGameVersions()
})
</script>

<template>
  <div class="flex min-h-0 min-w-0 gap-3">
    <!-- 左侧：目录/下载源设置 + 版本列表 -->
    <div class="flex min-h-0 min-w-0 flex-1 flex-col gap-3">
      <header class="flex min-w-0 items-start gap-2.5">
        <span class="mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-lg bg-deci-soft text-deci-primary-active">
          <Download :size="18" aria-hidden="true" />
        </span>
        <div class="min-w-0">
          <h1 class="text-lg leading-tight font-semibold text-deci-text">{{ t('downloads.title') }}</h1>
          <p class="mt-0.5 text-xs leading-relaxed text-gray-500">{{ t('downloads.subtitle') }}</p>
        </div>
      </header>

      <Card padding="p-2.5" class="flex shrink-0 flex-col gap-2">
        <div class="flex min-w-0 items-center gap-2">
          <FolderOpen :size="15" class="shrink-0 text-deci-primary-active" aria-hidden="true" />
          <span class="shrink-0 text-xs font-medium text-deci-text">{{ t('downloads.directoryLabel') }}</span>
          <span
            class="min-w-0 flex-1 truncate text-xs"
            :class="gamePath ? 'text-gray-600' : 'italic text-gray-500'"
            :title="gamePath || t('downloads.directoryNotSet')"
          >
            {{ gamePath || t('downloads.directoryNotSet') }}
          </span>
          <DefaultButton
            size="sm"
            :disabled="downloadBusy || !downloadStateHydrated"
            :title="!downloadStateHydrated ? t('downloads.installHintHydrating') : downloadBusy ? t('downloads.directoryLocked') : undefined"
            @click="onBrowse"
          >
            <FolderOpen :size="14" aria-hidden="true" />
            {{ t('downloads.changeDirectory') }}
          </DefaultButton>
        </div>

        <div class="flex min-w-0 items-center gap-2">
          <HardDriveDownload :size="15" class="shrink-0 text-deci-primary-active" aria-hidden="true" />
          <div class="min-w-0 flex-1">
            <div class="text-xs font-medium text-deci-text">{{ t('downloads.sourceLabel') }}</div>
            <div class="truncate text-xs text-gray-500" :title="t('downloads.sourceHint')">{{ t('downloads.sourceHint') }}</div>
          </div>
          <div class="w-60 shrink-0">
            <Dropdown
              :model-value="downloadSource"
              :options="sourceOptions"
              :aria-label="t('downloads.sourceLabel')"
              @update:model-value="onSourceChange"
            />
          </div>
        </div>
      </Card>

      <Card padding="p-3" class="flex min-h-0 flex-1 flex-col gap-2">
        <div class="flex min-w-0 items-center gap-2">
          <h2 class="shrink-0 text-sm font-semibold text-deci-text">{{ t('downloads.listTitle') }}</h2>
          <span v-if="showCount" class="min-w-0 truncate text-xs text-gray-500">
            {{ t('downloads.count', { count: filteredVersions.length }) }}
          </span>
          <span class="flex-1" />
          <DefaultButton :disabled="gameVersionsLoading" @click="onRefresh">
            <RefreshCw :size="14" :class="gameVersionsLoading ? 'animate-spin' : ''" aria-hidden="true" />
            {{ gameVersionsLoading ? t('common.refreshing') : t('downloads.refresh') }}
          </DefaultButton>
        </div>

        <div class="flex min-w-0 flex-wrap items-center gap-2">
          <div class="relative min-w-36 flex-1">
            <Search :size="14" class="pointer-events-none absolute top-1/2 left-2.5 -translate-y-1/2 text-gray-500" aria-hidden="true" />
            <input
              v-model="searchQuery"
              type="text"
              :aria-label="t('downloads.searchLabel')"
              :placeholder="t('downloads.searchPlaceholder')"
              class="h-8 w-full rounded-lg border border-deci-border bg-white/50 pr-8 pl-8 text-sm text-deci-text outline-none transition ease-out duration-150 placeholder:text-gray-500 hover:border-deci-hover focus-visible:border-deci-primary focus-visible:ring-2 focus-visible:ring-deci-primary/25"
            />
            <button
              v-if="searchQuery"
              type="button"
              class="absolute top-1/2 right-1 flex size-6 -translate-y-1/2 items-center justify-center rounded text-gray-500 transition hover:bg-deci-soft hover:text-deci-primary-active focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-deci-primary/40"
              :aria-label="t('downloads.clearSearch')"
              @click="searchQuery = ''"
            >
              <X :size="14" aria-hidden="true" />
            </button>
          </div>
          <div class="flex shrink-0 items-center gap-1" role="group" :aria-label="t('downloads.filterLabel')">
            <button
              v-for="option in filterOptions"
              :key="option.value"
              type="button"
              class="h-8 shrink-0 rounded-lg border px-2 text-xs transition duration-150 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-deci-primary/30"
              :class="
                activeFilter === option.value
                  ? 'border-deci-primary bg-deci-primary text-white'
                  : 'border-deci-border bg-white/30 text-deci-text hover:bg-deci-soft'
              "
              :aria-pressed="activeFilter === option.value"
              :data-filter="option.value"
              @click="onFilterChange(option.value)"
            >
              {{ option.label }}
            </button>
          </div>
        </div>

        <div class="min-h-0 flex-1 overflow-y-auto pr-1">
          <div v-if="gameVersionsLoading && gameVersions.length === 0" role="status" class="flex min-h-full flex-col items-center justify-center gap-2 px-3 py-4 text-center">
            <LoaderCircle :size="22" class="animate-spin text-deci-primary" aria-hidden="true" />
            <p class="text-xs text-gray-600">{{ t('downloads.loading') }}</p>
          </div>

          <div v-else-if="gameVersionsError" role="alert" class="flex min-h-full flex-col items-center justify-center gap-2 px-3 py-3 text-center">
            <CircleAlert :size="22" class="text-deci-danger" aria-hidden="true" />
            <p class="text-sm font-medium text-deci-text">{{ t('downloads.loadError') }}</p>
            <p class="max-w-full break-words text-xs leading-relaxed text-gray-600">
              {{ gameVersionsError.message || t('downloads.unknownError') }}
            </p>
            <p class="font-mono text-xs text-deci-danger">{{ t('downloads.errorCode', { code: gameVersionsError.code }) }}</p>
            <DefaultButton :disabled="gameVersionsLoading" @click="onRefresh">
              <RefreshCw :size="14" :class="gameVersionsLoading ? 'animate-spin' : ''" aria-hidden="true" />
              {{ t('downloads.retry') }}
            </DefaultButton>
          </div>

          <div v-else-if="gameVersions.length === 0" class="flex min-h-full flex-col items-center justify-center gap-2 px-3 py-3 text-center">
            <PackageOpen :size="22" class="text-deci-primary-active" aria-hidden="true" />
            <p class="text-sm font-medium text-deci-text">{{ t('downloads.empty') }}</p>
            <p class="text-xs leading-relaxed text-gray-600">{{ t('downloads.emptyHint') }}</p>
            <DefaultButton :disabled="gameVersionsLoading" @click="onRefresh">
              <RefreshCw :size="14" aria-hidden="true" />
              {{ t('downloads.retry') }}
            </DefaultButton>
          </div>

          <div v-else-if="filteredVersions.length === 0" class="flex min-h-full flex-col items-center justify-center gap-2 px-3 py-3 text-center">
            <Search :size="22" class="text-deci-primary-active" aria-hidden="true" />
            <p class="text-sm font-medium text-deci-text">{{ t('downloads.searchEmpty') }}</p>
            <p class="text-xs leading-relaxed text-gray-600">{{ t('downloads.searchEmptyHint') }}</p>
            <div class="flex items-center gap-2">
              <DefaultButton @click="clearFilters">
                <X :size="14" aria-hidden="true" />
                {{ t('downloads.clearFilters') }}
              </DefaultButton>
              <DefaultButton :disabled="gameVersionsLoading" @click="onRefresh">
                <RefreshCw :size="14" :class="gameVersionsLoading ? 'animate-spin' : ''" aria-hidden="true" />
                {{ t('downloads.retry') }}
              </DefaultButton>
            </div>
          </div>

          <ul v-else class="flex flex-col gap-1.5" :aria-label="t('downloads.listTitle')">
            <li v-for="version in filteredVersions" :key="version.id">
              <button
                type="button"
                class="flex w-full min-w-0 items-center gap-2 rounded-lg border px-2 py-1.5 text-left transition duration-150 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-deci-primary/30"
                :class="
                  isSelected(version.id)
                    ? 'border-deci-primary bg-deci-soft shadow-deci'
                    : 'border-transparent bg-white/30 hover:border-deci-border hover:bg-white/50'
                "
                :aria-pressed="isSelected(version.id)"
                :data-version-id="version.id"
                :title="t('downloads.selectVersion', { version: version.id })"
                @click="onSelectVersion(version.id)"
              >
                <span
                  aria-hidden="true"
                  class="flex size-4 shrink-0 items-center justify-center rounded-full border transition"
                  :class="isSelected(version.id) ? 'border-deci-primary bg-deci-primary text-white' : 'border-deci-border bg-white/40'"
                >
                  <Check v-if="isSelected(version.id)" :size="11" :stroke-width="2.5" />
                </span>
                <span class="min-w-0 flex-1">
                  <span class="flex min-w-0 items-center gap-1.5">
                    <span class="truncate font-mono text-xs font-semibold text-deci-text">{{ version.id }}</span>
                    <span
                      v-if="isLatest(version)"
                      class="shrink-0 rounded-full border border-deci-primary/40 px-1.5 text-[11px] leading-4 text-deci-primary-active"
                    >{{ t('downloads.latest') }}</span>
                    <span
                      v-if="isInstalled(version.id)"
                      class="shrink-0 rounded-full bg-deci-chip px-1.5 text-[11px] leading-4 text-deci-primary-active"
                    >{{ t('downloads.installed') }}</span>
                  </span>
                  <span class="mt-0.5 flex min-w-0 items-center gap-1.5 text-xs text-gray-500">
                    <span class="max-w-32 shrink-0 truncate rounded bg-deci-chip px-1.5 leading-4 text-deci-primary-active">
                      {{ typeLabel(version.type) }}
                    </span>
                    <span class="truncate">{{ formatDate(version.releaseTime) }}</span>
                  </span>
                </span>
              </button>
            </li>
          </ul>
        </div>

        <div class="flex min-w-0 shrink-0 items-center gap-3 border-t border-deci-border/70 pt-2">
          <div class="min-w-0 flex-1">
            <p v-if="selectedVersion" class="truncate text-xs font-medium text-deci-text" :title="selectedVersion.id">
              {{ t('downloads.selectedVersion', { version: selectedVersion.id }) }}
            </p>
            <p v-if="installHint" class="truncate text-xs text-gray-500" :title="installHint">{{ installHint }}</p>
          </div>
          <PrimaryButton :disabled="installDisabled" @click="onInstall">
            <LoaderCircle v-if="pendingStart" :size="14" class="animate-spin" aria-hidden="true" />
            <Download v-else :size="14" aria-hidden="true" />
            {{ pendingStart ? t('downloads.starting') : t('downloads.install') }}
          </PrimaryButton>
        </div>
      </Card>
    </div>

    <!-- 右侧：在途任务 / 最近终态，切页后由 store 恢复 -->
    <aside class="flex min-h-0 w-72 shrink-0 flex-col">
      <DownloadPanel />
    </aside>
  </div>
</template>
