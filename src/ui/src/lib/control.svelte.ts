// 自动操作（任务 390～393，设计见 docs/自动操作.md）：设置、风险同意、当前这批操作的进度
import { api, type ControlJob, type ControlMode, type ControlSettings } from './api'
import { app } from './state.svelte'

/** 风险说明的版本：说明有实质改动时加一，已同意旧版的人要重新看一遍 */
export const CONTROL_CONSENT_VERSION = 1

export const CONTROL_DEFAULTS: ControlSettings = {
  enabled: false,
  consent: 0,
  external: false,
  mode: 'dryRun',
  stopHotkey: 'Ctrl+Alt+Q',
  api: false,
  autoPlacement: false,
  fastPlacement: true,
}

export const MODES: { id: ControlMode; label: string; tip: string }[] = [
  { id: 'dryRun', label: '试运行', tip: '只在截图上标出会点哪里、拖到哪里，不碰游戏' },
  { id: 'confirm', label: '逐步确认', tip: '每一步做之前停下，你点「执行」才做' },
  { id: 'auto', label: '自动', tip: '一口气做完；极速模式下采用 MAA 滑动节奏直接完成摆位' },
]

class ControlStore {
  job = $state<ControlJob | null>(null)
  /** 风险说明页开着 */
  riskOpen = $state(false)
  /** 同意风险说明后直接切入自动放置模式 */
  private pendingAutoPlacement = false
  /** 浮条上点开的大图 */
  zoom = $state<string | null>(null)
  /** 浮条收掉了（这批结束后点「关闭」）；新的一批开始时重新显示 */
  dismissed = $state<string | null>(null)
  private autoDismissTimer: ReturnType<typeof setTimeout> | null = null
  /** 本机接口地址（api 开着时才有） */
  address = $state<string | null>(null)
  profile = $state('default')

  get settings(): ControlSettings {
    return { ...CONTROL_DEFAULTS, ...app.settings.control }
  }
  get consented() {
    return this.settings.consent >= CONTROL_CONSENT_VERSION
  }
  get running() {
    return this.job?.state === 'running' || this.job?.state === 'waitingConfirm'
  }
  /** 当前是否处于自动放置模式（否则为人工模式） */
  get autoPlacement() {
    return this.settings.enabled && this.settings.mode === 'auto' && Boolean(this.settings.autoPlacement)
  }

  private applyJob(j: ControlJob | null) {
    this.job = j
    if (this.autoDismissTimer) {
      clearTimeout(this.autoDismissTimer)
      this.autoDismissTimer = null
    }
    // 自动放置顺利完成后短暂停留即自动收起浮条，及时让出底部商店建议栏展示模型下一步决策。
    if (j && j.source === 'auto' && j.state === 'done') {
      const id = j.id
      this.autoDismissTimer = setTimeout(() => {
        if (this.job?.id === id && this.job.state === 'done') this.dismissed = id
        this.autoDismissTimer = null
      }, 1600)
    }
  }

  init() {
    api.controlJob().then((j) => this.applyJob(j)).catch(() => {})
    api.onControlJob((j) => this.applyJob(j))
    this.refreshApi()
  }

  refreshApi() {
    api.controlApi().then((s) => ((this.address = s.address), (this.profile = s.profile))).catch(() => {})
  }

  set(patch: Partial<ControlSettings>) {
    app.settings.control = { ...this.settings, ...patch }
    return app
      .saveSettings()
      .then(() => this.refreshApi())
      .catch((e) => app.showToast((e as Error).message, true))
  }

  /** 设置里的总开关：没同意过当前版本的风险说明就先开说明页 */
  toggle(on: boolean) {
    if (!on) {
      this.pendingAutoPlacement = false
      return this.set({ enabled: false, external: false, autoPlacement: false })
    }
    if (!this.consented) {
      this.pendingAutoPlacement = false
      return void (this.riskOpen = true)
    }
    return this.set({ enabled: true })
  }

  /** 人工模式 / 自动放置模式切换 */
  setAutoPlacement(on: boolean) {
    if (!on) {
      this.pendingAutoPlacement = false
      if (this.running && this.job?.source === 'auto') {
        api.stopControl().catch(() => {})
      }
      return this.set({ autoPlacement: false })
    }
    if (!this.consented) {
      this.pendingAutoPlacement = true
      return void (this.riskOpen = true)
    }
    return this.set({
      enabled: true,
      mode: 'auto',
      autoPlacement: true,
      fastPlacement: this.settings.fastPlacement ?? true,
    })
  }

  /** 关闭风险页但未同意 */
  cancelRisk() {
    this.riskOpen = false
    this.pendingAutoPlacement = false
  }

  /** 风险页勾选后点「开启」 */
  agree() {
    this.riskOpen = false
    const activateAuto = this.pendingAutoPlacement
    this.pendingAutoPlacement = false
    return this.set(
      activateAuto
        ? { enabled: true, consent: CONTROL_CONSENT_VERSION, mode: 'auto', autoPlacement: true, fastPlacement: true }
        : { enabled: true, consent: CONTROL_CONSENT_VERSION },
    )
  }

  async run(start: () => Promise<ControlJob>) {
    try {
      this.job = await start()
      this.dismissed = null
    } catch (e) {
      app.showToast((e as Error).message)
    }
  }
}

export const control = new ControlStore()
