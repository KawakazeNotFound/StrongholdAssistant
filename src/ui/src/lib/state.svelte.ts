// 界面状态：从 api 取数据，派生出各页要用的视图
import { ROMAN } from './assets'
import { api } from './api'
import { shareText } from './share'
import { unseenNotes } from './changelog'
import { unseenGameVersion } from './game-versions'
import { plaza } from './plaza.svelte'
import { cloud } from './sync.svelte'
import { tips } from './tips.svelte'
import { untrack } from 'svelte'
import { currentStage, stageView, editStage } from './stages'
import { ELITE_COVENANT, fillDefaults, defaultsFromLineup } from './opconfig'
import { roleLabel } from './roles'
import type { AppInfo, Catalog, Connection, Covenant, CovenantGoal, Equipment, Lineup, LineupGroup, LineupMember, MatchInfo, Operator, ScanStatus, Session, Settings, ShopAdvice, UpdateStatus } from './api'

export type Tab = 'match' | 'lineup' | 'codex' | 'history'
export type LineupView = 'target' | 'mine' | 'plaza' | 'skland'
export type Detail =
  | { kind: 'operator'; name: string }
  | { kind: 'equipment'; name: string }
  | { kind: 'covenant'; id: string }
  | { kind: 'boss'; id: string }
  | { kind: 'enemy'; id: string }

const detailKey = (detail: Detail) => 'id' in detail ? detail.id : detail.name

const [catalog, connection, match, lineups, session, settings, appInfo] = await Promise.all([
  api.catalog(),
  api.connection(),
  api.match(),
  api.lineups(),
  api.session(),
  api.settings(),
  api.appInfo(),
])

const covenantById = new Map(catalog.covenants.map((c) => [c.id, c]))
const operatorByName = new Map(catalog.operators.map((o) => [o.name, o]))
const equipmentByName = new Map(catalog.equipment.map((e) => [e.name, e]))

/** 干员带上转职后的全部盟约 */
const FOLD_KEY = 'stronghold.folded'
function readFolded(): Record<string, boolean> {
  try {
    return JSON.parse(localStorage.getItem(FOLD_KEY) ?? '{}')
  } catch {
    return {}
  }
}

/** 阵容要追踪的全部装备：通用装备 + 每名干员的候选装备，去重 */
/** 追踪用的名单：干员名和装备名（含候选装备） */
const lists = (l: Lineup | null) => l && { ops: l.members.map((m) => m.name), eqs: lineupEquipment(l) }

export const lineupEquipment = (l: Lineup) => [...new Set([...l.equipment, ...l.members.flatMap((m) => m.equipment?.map((x) => x.name) ?? [])])]

export const covenantsOf = (m: LineupMember) => {
  const o = operatorByName.get(m.name)!
  // 带着变形同构体时，身上每件转职装备（如卡西米尔竞技旗）都给这名干员加一个对应盟约，和后端 CovenantCalculator 一致（v1.2.8）
  const eqs = m.equipment?.map((x) => x.name) ?? []
  const shift = eqs.includes('变形同构体') ? eqs.flatMap((n) => equipmentByName.get(n)?.transformBond ?? []) : []
  return [...new Set([...o.core, ...o.extra, ...(m.transform ? [m.transform] : []), ...shift])]
}

export type SettingsTab = 'game' | 'window' | 'keys' | 'control' | 'account' | 'about'

export class AppState {
  catalog: Catalog = catalog
  connection = $state<Connection>(connection)
  match = $state<MatchInfo>(match)
  /** 单人规程商店建议（409），设置 shopAdvice 关着时宿主不推 */
  shopAdvice = $state<ShopAdvice | null>(null)
  lineups = $state<Lineup[]>(lineups)
  session = $state<Session>(session)
  tab = $state<Tab>((location.hash.slice(1) as Tab) || 'match')
  /** 顶栏追踪的「N 项」点进图鉴时置 true，图鉴页打开「追踪中」后清掉（v1.2.7） */
  codexTracked = $state(false)
  /** 从「本版改动」弹窗点进来：图鉴切到「版本」 */
  codexVersion = $state(false)
  /** 从详情点「在图谱中查看」：图鉴切到「图谱」并聚焦对应干员或盟约 */
  codexGraph = $state<{ kind: 'operator'; name: string } | { kind: 'covenant'; id: string } | null>(null)
  lineupView = $state<LineupView>('target')
  /** 详情是一叠面板（SA-14）：面板里点干员、盟约、装备压一层，关闭只关最上面一层 */
  detailStack = $state<Detail[]>([])
  get detail(): Detail | null {
    return this.detailStack.at(-1) ?? null
  }
  /** 从面板外打开或关掉详情：整叠换掉 */
  set detail(detail: Detail | null) {
    this.detailStack = detail ? [detail] : []
  }
  /** 面板里打开：已经在叠里的就回到那一层，不重复压 */
  pushDetail(detail: Detail) {
    const i = this.detailStack.findIndex((x) => x.kind === detail.kind && detailKey(x) === detailKey(detail))
    if (i >= 0) this.detailStack = this.detailStack.slice(0, i + 1)
    else this.detailStack.push(detail)
  }
  popDetail() {
    this.detailStack.pop()
  }
  /** 正在编辑的阵容草稿；新建时 id 为空串 */
  editing = $state<Lineup | null>(null)
  matchEdit = $state(false)
  /**
   * 「添加禁用干员」面板：盟约 id = 从这个盟约组点开（只列它的干员），true = 不限盟约，false = 关闭；
   * { cov, slot } = 从某组没认出的格子点开，先列这一格的候选，选了就关
   */
  banPicker = $state<string | boolean | { cov: string; slot: number }>(false)
  scanning = $state(false)
  settings = $state<Settings>(settings)
  appInfo: AppInfo = appInfo
  /** 现在按哪套游戏主题算（v0.9.2）：自动识别时用宿主认到的，还没认出来就用上次认到 / 手动选的 */
  get gameTheme() {
    return (this.settings.gameThemeAuto && this.connection.theme) || this.settings.gameTheme
  }
  /** 游戏是管理员身份、助手不是：单独按的键收不到，「按住才显示」也做不了（v0.9.1），只有组合键能用 */
  /**
   * 前台截屏（BitBlt）+ 覆盖模式（440）：截到的是屏幕上看得到的画面，侧栏盖住的那块也会截进去，
   * 识别棋盘、场上前要先收起侧栏
   */
  get captureCovered() {
    return this.connection.state === 'connected' && !!this.connection.overlay && this.connection.capture === 'bitblt'
  }
  /** 收起侧栏的说法：有快捷键时带上 */
  get collapseHow() {
    return this.settings.toggleHotkey ? `先收起侧栏（${this.settings.toggleHotkey}）` : '先收起侧栏'
  }
  get keysBlocked() {
    return !this.appInfo.elevated && this.connection.gameElevated === true
  }
  update = $state<UpdateStatus>({ state: 'idle' })
  settingsOpen = $state(false)
  /** 设置分页；从更新横幅打开时直接到「关于」 */
  settingsTab = $state<SettingsTab>('game')
  /** 点过「更新」「安装并重启」：下好就装；失败时横幅继续显示原因 */
  updateTried = $state(false)
  /** 自动检查发现新版后在后台下载过（v1.0.4）：下载失败时横幅也说原因 */
  updateAuto = $state(false)
  /** 「导入分享码」面板 */
  importOpen = $state(false)
  /** 打开导入面板时预先填进去的文字（从网站「在助手里打开」带过来的分享码） */
  importPrefill = $state('')
  /** 更新日志面板 */
  changelogOpen = $state(false)
  /** 更新后第一次打开要弹的「这一版有什么新东西」 */
  whatsNew = $state(unseenNotes(appInfo.version))
  /** 换了游戏版本后第一次打开要弹的「本版改动」（434），排在 whatsNew 后面 */
  gameNews = $state(unseenGameVersion())
  /** 底部轻提示，几秒后自动消失；bad = 操作失败 */
  toast = $state<{ text: string; bad?: boolean } | null>(null)
  private toastTimer = 0
  /** 最近一次识别的结果说明 */
  scanNote = $state<ScanStatus | null>(null)
  /** 收起的分组（本局页等），记在本机，下次打开保持 */
  folded = $state<Record<string, boolean>>(readFolded())
  /** 收起：strip 收成竖条，up 向上收起（只留标题栏和追踪列表），false 展开 */
  collapsed = $state<false | 'strip' | 'up'>(false)
  /** 工作台（v0.7.0）：宽窗口，编阵容、逛广场、翻图鉴；每次启动都是侧栏 */
  // 启动形态由宿主按设置决定（v0.7.2），界面跟着它
  workbench = $state(appInfo.workbench ?? false)
  /** 工作台最大化（v0.9.8），宿主推送 */
  maximized = $state(false)
  /** 启动与关闭过渡：boot 等网页可见，in 入场，out 关闭前退场 */
  phase = $state<'boot' | 'in' | 'out'>('boot')

  target = $derived(this.lineups.find((l) => l.id === this.session.targetLineupId) ?? null)
  /** 目标阵容的当前阶段（allStages 下标）：固定了用固定的，否则按读到的回合数（v0.7.0） */
  stageIx = $derived(this.target ? currentStage(this.target, this.session.stage, this.match.economy?.round ?? null) : 0)
  /** 目标阵容当前阶段的样子（本阶段 + 后面阶段的关键干员）。追踪、顶栏、目标页、商店标记都按它；没有阶段时就是整套阵容 */
  active = $derived(this.target ? stageView(this.target, this.stageIx) : null)
  banned = $derived(new Set(this.match.bannedOperators))
  /** 按格位推测出来、还没确认的禁用干员 */
  inferred = $derived(new Set(this.match.banGroups.flatMap((g) => g.slots.flatMap((s) => (s.inferred && s.name ? [s.name] : [])))))
  // 追踪（2026-11-11 起）：商店里标记的就是 session.tracked / trackedEquipment 这两张表，顶栏原样列出、点一下取消。
  // 设为目标时把名单加进来，取消或换目标时把旧名单移出；干员会反复买卖，所以不记「已持有」
  tracked = $derived(new Set(this.session.tracked))
  trackedEq = $derived(new Set(this.session.trackedEquipment))
  /** 目标阵容里标了「优先」的装备（商店按关键标记，追踪列表里挂在干员旁边） */
  priorityEq = $derived(new Set(this.active?.members.flatMap((m) => m.equipment?.filter((x) => x.priority).map((x) => x.name) ?? []) ?? []))
  /** 顶栏的追踪列表：目标名单里的在前（关键在最前），再是单独追踪的 */
  trackedOps = $derived.by(() => {
    const order = new Map((this.active?.members ?? []).map((m, i) => [m.name, (m.key ? 0 : 1000) + i]))
    return [...this.session.tracked].sort((a, b) => (order.get(a) ?? 1e6) - (order.get(b) ?? 1e6))
  })
  /** 目标名单里被取消追踪的个数（顶栏给「全部追踪」用） */
  untrackedInTarget = $derived(
    this.active ? this.active.members.filter((m) => !this.tracked.has(m.name)).length + lineupEquipment(this.active).filter((n) => !this.trackedEq.has(n)).length : 0,
  )
  /** 目标盟约的人数：按目标名单算（盟约在游戏里有没有生效，游戏里看得到） */
  goalProgress = $derived(this.active ? goalProgress(this.active.goals, this.active.members, this.active.members.map((m) => m.name), this.active.groups) : [])
  /** 目标盟约里还能抓的其他干员：不在名单里、没被禁、可招募；覆盖目标盟约越多越靠前 */
  pickable = $derived.by(() => {
    const t = this.active
    if (!t) return []
    return rankForGoals(t.goals, this.catalog.operators).filter((o) => !t.members.some((m) => m.name === o.name) && !this.banned.has(o.name))
  })
  /** 特别关注（跨局保留） */
  focusOps = $derived(new Set(this.settings.focusOperators))
  pinned = $derived(new Set(this.settings.pinnedLineups))
  focusCovs = $derived(new Set(this.settings.focusCovenants))

  constructor() {
    // 同一个目标阵容换了阶段（到回合自动换，或目标页手动切）：追踪像换目标一样整体换掉，用户手动加的保留
    $effect.root(() => {
      let prev: Lineup | null = null
      let prevKey = ''
      $effect(() => {
        const v = this.active
        const key = `${this.target?.id}:${this.stageIx}`
        untrack(() => {
          if (prev && v && prev.id === v.id && key !== prevKey) {
            this.retrack(lists(prev), lists(v))
            this.save()
          }
          prev = v && $state.snapshot(v)
          prevKey = key
        })
      })
    })
    // 宿主识别到新的开局信息页时推送
    api.onMatch((m) => (this.match = m))
    api.onConnection((c) => (this.connection = c))
    api.onSettings?.((s) => {
      const wasAuto = Boolean(this.settings.control?.autoPlacement)
      this.settings = s
      if (wasAuto && !s.control?.autoPlacement) this.showToast('检测到手动接管，已切回人工模式')
    })
    // 单人规程商店建议（409）：按 stateRevision 只留最新一条
    api.onShopAdvice((a) => {
      if (!this.shopAdvice || a.stateRevision > this.shopAdvice.stateRevision) this.shopAdvice = a
    })
    api.onScan((s) => {
      this.scanning = s.busy
      if (s.message) this.scanNote = s
    })
    // 下载中、下好了的推送不带更新内容，沿用发现新版时拿到的，横幅「更新了什么」还能看
    api.onUpdate((u) => (this.update = u.version && u.version === this.update.version ? { notes: this.update.notes, notesUrl: this.update.notesUrl, ...u } : u))
    api.onWindow(() => (this.phase = 'out'))
    api.onMaximized((m) => (this.maximized = m))
    // 收起 / 展开快捷键：工作台里最小化（再按由宿主恢复），侧栏里收起和展开来回切
    api.onHotkey(() => {
      if (this.workbench) api.windowCommand('minimize')
      else if (this.collapsed) this.setCollapsed(false)
      else this.collapse()
    })
    // 自动检查更新：启动时查一次，开着时每两小时再查；启动那次失败了过十分钟再试一次（v1.0.4：原来只在启动时查，
    // 一直开着的人发现不了新版，失败也不提示）
    this.autoCheckUpdate()
    setInterval(() => this.autoCheckUpdate(), 60_000)
    // 我的错题本（436）读好再开云同步
    tips.init().then(() => cloud.init(this))
  }

  saveSettings() {
    cloud.beforeSaveSettings()
    return api.saveSettings($state.snapshot(this.settings))
  }
  private lastUpdateCheck = 0
  private updateRetried = false
  async checkUpdate() {
    this.lastUpdateCheck = Date.now()
    this.update = await api.checkUpdate()
  }
  private async autoCheckUpdate() {
    const s = this.update.state
    // 已经有新版、正在查、在下载或已下好、下载失败了（横幅在说原因）就不动
    if (!this.settings.autoCheckUpdate || this.updateTried || this.updateAuto || !['idle', 'latest', 'failed'].includes(s)) return
    const retry = s === 'failed' && !this.updateRetried
    if (Date.now() - this.lastUpdateCheck < (retry ? 10 * 60_000 : 2 * 3600_000)) return
    if (retry) this.updateRetried = true
    await this.checkUpdate()
    // 发现新版就在后台下好，下好了横幅上点一下安装并重启（v1.0.4）
    if (this.update.state === 'available' && !this.updateTried && this.settings.autoDownloadUpdate) {
      this.updateAuto = true
      api.downloadUpdate()
    }
  }
  applyUpdate() {
    this.updateTried = true
    api.applyUpdate()
  }
  openSettings(tab?: SettingsTab) {
    if (tab) this.settingsTab = tab
    this.settingsOpen = true
  }

  /** 收起或展开。向上收起时窗口高度由 App 量好内容再发 collapseUp */
  setCollapsed(v: false | 'strip' | 'up') {
    this.collapsed = v
    if (!v) return void api.windowCommand('expand')
    this.setTab(this.tab) // 关掉所有弹层
    if (v === 'strip') api.windowCommand('collapse')
  }
  /** 进出工作台 */
  setWorkbench(on: boolean) {
    if (on && this.collapsed) this.collapsed = false
    this.workbench = on
    if (!on) this.maximized = false
    api.windowCommand(on ? 'workbench' : 'sidebar')
  }
  /** 工作台最大化 / 还原（v0.9.8） */
  toggleMaximize() {
    if (this.workbench) api.windowCommand(this.maximized ? 'restore' : 'maximize')
  }
  /** 标题栏的收起按钮：按设置里的收起方式 */
  collapse() {
    this.setCollapsed(this.settings.collapseMode)
  }

  toggleFold(key: string) {
    this.folded[key] = !this.folded[key]
    try {
      localStorage.setItem(FOLD_KEY, JSON.stringify(this.folded))
    } catch {}
  }

  cov(id: string): Covenant {
    return covenantById.get(id)!
  }
  op(name: string): Operator {
    return operatorByName.get(name)!
  }
  /** 干员头像、图鉴卡的悬停提示（435）：名字等阶、核心 / 附加盟约，再按需加转职、不可招募、本局禁用 */
  opTip(name: string, transform?: string) {
    const o = this.op(name)
    const names = (ids: string[]) => ids.map((id) => this.cov(id).name).join('、')
    return [
      `${name} · ${ROMAN[o.tier]} 阶`,
      o.core.length && `核心：${names(o.core)}`,
      o.extra.length && `附加：${names(o.extra)}`,
      o.roles?.length && `定位：${o.roles.map(roleLabel).join('、')}`,
      transform && `转职：${this.cov(transform).name}`,
      o.obtain,
      this.banned.has(name) && '本局禁用',
    ].filter(Boolean).join('\n')
  }
  eq(name: string): Equipment {
    return equipmentByName.get(name)!
  }
  matchCovenant(id: string) {
    return this.match.covenants.find((c) => c.id === id)
  }
  bannedIn(l: { members: LineupMember[] }) {
    return l.members.filter((m) => this.banned.has(m.name))
  }
  /** 本局适不适合用这套阵容：名单半数以上被禁的垫底（没设目标盟约的阵容也不例外），其次目标盟约阵容不完整的个数，再次被禁人数；越小越好 */
  lineupPenalty(l: Lineup) {
    const banned = this.bannedIn(l).length
    return (banned * 2 >= l.members.length && banned > 0 ? 1000 : 0)
      + l.goals.filter((g) => this.matchCovenant(g.id)?.incomplete).length * 100 + banned
  }

  private save() {
    api.saveSession({ ...$state.snapshot(this.session), owned: [] })
  }
  /** 换目标：旧目标的名单移出追踪，新目标的名单全部加进来；单独追踪的不动 */
  setTarget(id: string | null) {
    const old = this.active
    const l = this.lineups.find((x) => x.id === id) ?? null
    const next = l && stageView(l, currentStage(l, null, this.match.economy?.round ?? null))
    this.retrack(lists(old), lists(next))
    this.session.targetLineupId = id
    this.session.stage = null
    this.save()
  }
  /** 目标页切阶段：i 为 allStages 下标，null 回到自动（按回合）。追踪跟着换（由下面的 effect 统一处理） */
  setStage(i: number | null) {
    this.session.stage = i
    this.save()
  }
  /** 追踪表里先去掉 drop、再加上 add（去重） */
  private retrack(drop: { ops: string[]; eqs: string[] } | null, add: { ops: string[]; eqs: string[] } | null) {
    const s = this.session
    const ops = s.tracked.filter((n) => !drop?.ops.includes(n))
    const eqs = s.trackedEquipment.filter((n) => !drop?.eqs.includes(n))
    s.tracked = [...ops, ...(add?.ops ?? []).filter((n) => !ops.includes(n))]
    s.trackedEquipment = [...eqs, ...(add?.eqs ?? []).filter((n) => !eqs.includes(n))]
  }
  /** 目标名单里取消过追踪的重新全部追踪 */
  trackTarget() {
    this.retrack(null, lists(this.active))
    this.save()
  }
  toggleTracked(name: string) {
    const s = this.session.tracked
    this.session.tracked = s.includes(name) ? s.filter((n) => n !== name) : [...s, name]
    this.save()
  }
  toggleTrackedEq(name: string) {
    const s = this.session.trackedEquipment
    this.session.trackedEquipment = s.includes(name) ? s.filter((n) => n !== name) : [...s, name]
    this.save()
  }

  async rescan() {
    this.scanning = true
    this.scanNote = null
    try {
      this.match = await api.rescan()
      this.matchEdit = false
    } catch (e) {
      this.scanNote = { busy: false, ok: false, message: (e as Error).message }
    } finally {
      this.scanning = false
    }
  }
  /** 资金行「+ 收入」：点上识别不了的收入，从下回合起算进预计 */
  async addIncome(source: string, elite: boolean) {
    this.match = await api.addIncome(source, elite)
  }
  async removeIncome(id: string) {
    this.match = await api.removeIncome(id)
  }
  async setMatchStrategy(id: string | null) {
    this.match = await api.setMatchStrategy(id)
  }
  async toggleCovenantIncomplete(id: string) {
    this.match = await api.setCovenantIncomplete(id, !this.matchCovenant(id)!.incomplete)
  }
  resetMatch() {
    return this.attempt(async () => {
      this.match = await api.resetMatch()
      this.matchEdit = false
      this.scanNote = null
      this.showToast('已清空本局信息')
    })
  }
  async toggleBanned(name: string) {
    this.match = await api.setOperatorBanned(name, !this.banned.has(name))
  }
  /** 本回合敌人手动补上 / 去掉（任务 200） */
  setRoundEnemy(name: string, present: boolean) {
    return this.attempt(async () => {
      this.match = await api.setRoundEnemy(name, present)
    })
  }
  /** 明确设成禁用 / 不禁用：确认推测、说「不是他」、从候选里选 */
  async setBanned(name: string, v: boolean) {
    this.match = await api.setOperatorBanned(name, v)
  }

  /** 切换顶部标签：所有弹层（详情、编辑器、添加禁用、导入、设置）一起关掉 */
  setTab(t: Tab) {
    this.detail = null
    this.editing = null
    this.banPicker = false
    this.importOpen = false
    this.settingsOpen = false
    this.changelogOpen = false
    plaza.viewing = null
    plaza.publishing = null
    this.tab = t
  }

  /** 阵容卡菜单「用这套阵容更新我的默认」：把阵容里写了的技能、模组同步成我的默认 */
  defaultsFromLineup(l: Lineup) {
    const { next, changed } = defaultsFromLineup(l, (n) => this.op(n), this.settings.operatorDefaults)
    if (!changed) return this.showToast('这套阵容的技能和模组和我的默认一样')
    this.settings.operatorDefaults = next
    this.saveSettings()
    this.showToast(`已更新 ${changed} 名干员的默认技能和模组`)
  }

  showToast(text: string, bad = false) {
    this.toast = { text, bad }
    clearTimeout(this.toastTimer)
    this.toastTimer = window.setTimeout(() => (this.toast = null), bad ? 4500 : 2600)
  }
  /** 宿主回错（文件被占用、数据无效等）时把原因用提示条显示出来，不能让操作没反应 */
  private async attempt(f: () => Promise<void>) {
    try {
      await f()
    } catch (e) {
      this.showToast((e as Error).message, true)
    }
  }
  /** 复制分享码（连同阵容名的一整句，贴到群里也看得懂） */
  /** 右键「复制一份」：存成一套新阵容（名字加「副本」），在它基础上改 */
  duplicateLineup(l: Lineup) {
    return this.attempt(async () => {
      const saved = await api.saveLineup({ ...$state.snapshot(l), id: '', name: `${l.name} 副本`.slice(0, 30), updatedAt: new Date().toISOString() })
      this.lineups = await api.lineups()
      this.showToast(`已复制成「${saved.name}」`)
    })
  }
  /** 右键改目标阵容的策略（不进编辑器） */
  setTargetStrategy(id: string | null) {
    const t = this.target
    if (!t) return
    return this.attempt(async () => {
      await api.saveLineup({ ...$state.snapshot(t), strategyId: id, updatedAt: new Date().toISOString() })
      this.lineups = await api.lineups()
    })
  }
  /** 顶栏右键「清空追踪」：干员和装备都不追踪了，目标不变 */
  clearTracked() {
    this.session.tracked = []
    this.session.trackedEquipment = []
    this.save()
  }
  copyShare(l: Lineup) {
    return this.attempt(async () => {
      await api.copyText(shareText($state.snapshot(l), this.catalog))
      this.showToast(`已复制「${l.name}」的分享码`)
    })
  }
  /** 分享码导入成新阵容；asTarget 时顺便设为目标 */
  /** stay：留在当前页面（森空岛列表里连着挑几篇时用），只弹提示 */
  importLineup(l: Lineup, asTarget: boolean, stay = false) {
    return this.attempt(() => this.doImport(l, asTarget, stay))
  }
  /** 一次导入几套（广场多选）：逐个保存，最后刷新一次列表，不切页面；成功时不弹提示（调用方说结果），出错时提示到第几套；返回存好了几套 */
  async importMany(ls: Lineup[]) {
    let n = 0
    try {
      for (const l of ls) {
        await api.saveLineup(this.filled($state.snapshot(l) as Lineup))
        n++
      }
    } catch (e) {
      this.showToast(`导入到第 ${n + 1} 套时出错：${(e as Error).message}`, true)
    }
    this.lineups = await api.lineups()
    return n
  }
  /** 存阵容前把默认技能、模组写进去（默认只预填，之后改默认不影响已有阵容） */
  private filled(l: Lineup) {
    return fillDefaults(l, (n) => this.op(n), this.settings.operatorDefaults)
  }
  private async doImport(l: Lineup, asTarget: boolean, stay = false) {
    const saved = await api.saveLineup(this.filled(l))
    this.lineups = await api.lineups()
    if (asTarget) this.setTarget(saved.id)
    this.importOpen = false
    if (asTarget || !stay) this.lineupView = asTarget ? 'target' : 'mine'
    this.showToast(asTarget ? `已导入「${saved.name}」并设为目标` : `已导入「${saved.name}」`)
  }

  edit(l: Lineup | null) {
    this.detail = null
    this.editing = l ? structuredClone($state.snapshot(l)) : { id: '', name: '', goals: [], members: [], equipment: [], strategyId: null, source: 'user', updatedAt: new Date().toISOString() }
  }
  /** 编辑器保存；失败时抛出，编辑器自己把原因显示在底栏 */
  async saveEditing() {
    const before = this.active && this.active.id === this.editing!.id ? $state.snapshot(this.active) : null
    const saved = await api.saveLineup(this.filled($state.snapshot(this.editing!)))
    if (before) {
      const after = stageView(saved, this.stageIx)
      const names = (l: Lineup) => l.members.map((m) => m.name)
      const gone = { ops: names(before).filter((n) => !names(after).includes(n)), eqs: lineupEquipment(before).filter((n) => !lineupEquipment(after).includes(n)) }
      const added = { ops: names(after).filter((n) => !names(before).includes(n)), eqs: lineupEquipment(after).filter((n) => !lineupEquipment(before).includes(n)) }
      this.retrack(gone, added)
      this.save()
    }
    this.lineups = await api.lineups()
    this.editing = null
    return saved
  }
  deleteLineup(id: string) {
    return this.deleteLineups([id])
  }
  /** 批量删除（435）：逐套走宿主的 deleteLineup；置顶里的 id 一并移掉 */
  deleteLineups(ids: string[]) {
    return this.attempt(async () => {
      for (const id of ids) {
        await api.deleteLineup(id)
        cloud.deleted(id)
      }
      if (ids.includes(this.session.targetLineupId!)) this.setTarget(null)
      if (this.settings.pinnedLineups.some((id) => ids.includes(id))) {
        this.settings.pinnedLineups = this.settings.pinnedLineups.filter((id) => !ids.includes(id))
        this.saveSettings()
      }
      this.lineups = await api.lineups()
      this.editing = null
    })
  }
  /** 置顶 / 取消置顶（435）：新置顶的排在已置顶的后面 */
  setPinned(ids: string[], on: boolean) {
    const s = this.settings.pinnedLineups.filter((id) => !ids.includes(id))
    this.settings.pinnedLineups = on ? [...s, ...ids] : s
    this.saveSettings()
  }

  /** 编辑器里切换目标盟约档位：无 → I → II → 无 */
  cycleGoal(id: string) {
    const e = this.editing!
    const max = this.cov(id).thresholds.length >= 2 ? 2 : 1
    const cur = e.goals.find((g) => g.id === id)?.level ?? 0
    const next = (cur + 1) % (max + 1)
    const rest = e.goals.filter((g) => g.id !== id)
    e.goals = next ? [...rest, { id, level: next as 1 | 2 }] : rest
  }
  /** 详情面板里把干员加入 / 移出目标；目标阵容存好了才改追踪 */
  toggleMember(name: string) {
    return this.saveTarget(() => {
      const has = this.active!.members.some((m) => m.name === name)
      const t = editStage($state.snapshot(this.target!), this.stageIx, (s) => ({ ...s, members: has ? s.members.filter((m) => m.name !== name) : [...s.members, { name }] }))
      return [t, has ? { ops: [name], eqs: [] } : null, has ? null : { ops: [name], eqs: [] }]
    })
  }
  /** 详情面板、右键菜单里把装备加入 / 移出目标 */
  toggleTargetEq(name: string) {
    return this.saveTarget(() => {
      const has = this.active!.equipment.includes(name)
      const t = editStage($state.snapshot(this.target!), this.stageIx, (s) => ({ ...s, equipment: has ? s.equipment.filter((n) => n !== name) : [...s.equipment, name] }))
      return [t, has ? { ops: [], eqs: [name] } : null, has ? null : { ops: [], eqs: [name] }]
    })
  }
  // 目标阵容的修改排队：连点时每次都基于上一次存好的阵容，不会用旧快照盖掉前一次
  private targetQueue: Promise<void> = Promise.resolve()
  private saveTarget(edit: () => [Lineup, { ops: string[]; eqs: string[] } | null, { ops: string[]; eqs: string[] } | null]) {
    return (this.targetQueue = this.targetQueue.then(() =>
      this.attempt(async () => {
        const [t, drop, add] = edit()
        const saved = await api.saveLineup(this.filled(t))
        this.lineups = this.lineups.map((l) => (l.id === saved.id ? saved : l))
        this.retrack(drop, add)
        this.save()
      }),
    ))
  }
  /** 导入备份后重新读阵容、本局状态和设置 */
  async reloadData() {
    ;[this.lineups, this.session, this.settings] = await Promise.all([api.lineups(), api.session(), api.settings()])
    await tips.init()
  }
  toggleOnTop() {
    this.settings.alwaysOnTop = !this.settings.alwaysOnTop
    this.saveSettings()
  }
  toggleFocusOp(name: string) {
    const s = this.settings.focusOperators
    this.settings.focusOperators = s.includes(name) ? s.filter((n) => n !== name) : [...s, name]
    this.saveSettings()
  }
  toggleFocusCov(id: string) {
    const s = this.settings.focusCovenants
    this.settings.focusCovenants = s.includes(id) ? s.filter((c) => c !== id) : [...s, id]
    this.saveSettings()
  }
}

const hasCov = (o: Operator, id: string) => o.core.includes(id) || o.extra.includes(id)

export interface GoalProgress {
  covenant: Covenant
  level: 1 | 2
  need: number // 目标档位的人数
  have: number // 已有人数
  active: boolean // 达到第一档
  done: boolean // 达到目标档位
}

/** 「调和」盟约 id */
export const HARMONY = 'mani'
/**
 * 调和（SA-8，v1.4.0）：每名带「调和」的干员给阵容里已经出现的每个核心盟约 +1，附加盟约不加，
 * 和后端 CovenantCalculator 一致。base 是不算调和时的人数，为 0 说明这个核心盟约没出现，不加
 */
const withHarmony = (c: Covenant, base: number, harmony: number) => (c.kind === 'core' && base > 0 ? base + harmony : base)

/** 目标盟约的人数进度。names 是要计数的干员（已持有的，或编辑时的名单）；名单里的转职盟约也算 */

/**
 * groups：「一组」干员（v1.0.1）。每组最多算「任选」的那几个：组里有这个盟约的人数和 need 取小的，加到人数里
 * （按能凑到的算：任选 2、组里有 2 个不屈，不屈就 +2）
 */
export function goalProgress(goals: CovenantGoal[], members: LineupMember[], names: Iterable<string>, groups: LineupGroup[] = []): GoalProgress[] {
  const byName = new Map(members.map((m) => [m.name, m]))
  const all = [...names]
  const list = all.map((n) => covenantsOf(byName.get(n) ?? { name: n }))
  const fromGroups = (id: string) =>
    groups.reduce((s, g) => s + Math.min(g.need, g.members.filter((m) => (id === ELITE_COVENANT ? m.elite : covenantsOf(m).includes(id))).length), 0)
  const harmony = list.filter((cs) => cs.includes(HARMONY)).length + fromGroups(HARMONY)
  return goals.map((g) => {
    const covenant = covenantById.get(g.id)!
    const base = (g.id === ELITE_COVENANT ? all.filter((n) => byName.get(n)?.elite).length : list.filter((cs) => cs.includes(g.id)).length) + fromGroups(g.id)
    const have = withHarmony(covenant, base, harmony)
    const need = covenant.thresholds[g.level - 1]
    return { covenant, level: g.level, need, have, active: have >= covenant.thresholds[0], done: have >= need }
  })
}

/**
 * 名单能凑出的非目标盟约：至少有一名干员带着的都列出（精锐盟约看精锐人数）。
 * need 是下一个没达到的档位，全达到就是最高档；已激活的排前面，同样按人数从多到少
 */
export function otherBonds(goals: CovenantGoal[], members: LineupMember[]): GoalProgress[] {
  const skip = new Set(goals.map((g) => g.id))
  const ids = new Set(members.flatMap(covenantsOf))
  if (members.some((m) => m.elite)) ids.add(ELITE_COVENANT)
  const harmony = members.filter((m) => covenantsOf(m).includes(HARMONY)).length
  return [...ids]
    .filter((id) => !skip.has(id) && covenantById.has(id))
    .map((id) => {
      const c = covenantById.get(id)!
      const have = withHarmony(c, id === ELITE_COVENANT ? members.filter((m) => m.elite).length : members.filter((m) => covenantsOf(m).includes(id)).length, harmony)
      const ix = c.thresholds.findIndex((n) => have < n)
      const level = (ix < 0 ? c.thresholds.length : ix + 1) as 1 | 2
      return { covenant: c, level, need: c.thresholds[level - 1], have, active: have >= c.thresholds[0], done: ix < 0 }
    })
    .sort((a, b) => +b.active - +a.active || b.have - a.have)
}

/** 按目标盟约挑干员：至少有一个目标盟约、可招募；覆盖目标越多越靠前，同样多按等阶从高到低 */
export function rankForGoals(goals: CovenantGoal[], ops: Operator[]): Operator[] {
  const hits = (o: Operator) => goals.filter((g) => hasCov(o, g.id)).length
  return ops.filter((o) => !o.obtain && hits(o)).sort((a, b) => hits(b) - hits(a) || b.tier - a.tier)
}

export const app = new AppState()
