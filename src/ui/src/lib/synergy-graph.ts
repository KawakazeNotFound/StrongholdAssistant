// 羁绊图谱画布引擎：按当前皮肤的 CSS 令牌实时配色，零外部依赖。
// 支持三种视图：8 人编队协同网（squad）、单干员聚焦网（ego）、阵营星图（covenant）。
import type { Covenant, CovenantId, Operator, Tier } from './api'
import { asset } from './assets'

export type GraphMode = 'squad' | 'ego' | 'covenant'
export const MAX_SQUAD = 8

export interface SquadCovenantEntry {
  cov: Covenant
  members: Operator[]
  rawCount: number
  harmonyBonus: number
  effectiveCount: number
  activateCount: number
  activated: boolean
  isSoloBroken: boolean
  missing: number
}

export interface SquadCandidate {
  op: Operator
  matchedCovs: CovenantId[]
  fillsPending: CovenantId[]
  banned: boolean
  score: number
}

export interface SquadAnalysis {
  squadOps: Operator[]
  covenants: SquadCovenantEntry[]
  candidates: SquadCandidate[]
  hasHarmony: boolean
}

export interface GraphOptions {
  mode: GraphMode
  centerOp: string
  centerCov: CovenantId
  squad: string[]
  selectedOp: string | null
  showBridges: boolean
  includeDiy: boolean
  hideBanned: boolean
  squadShowCandidates: boolean
  squadOnlyMultiBridge: boolean
  tierFilter: Tier | null
  banned: ReadonlySet<string>
  inferred: ReadonlySet<string>
  tracked: ReadonlySet<string>
  incompleteCovs: ReadonlySet<CovenantId>
}

export interface GraphData {
  operators: Operator[]
  covenants: Covenant[]
  opByName: Map<string, Operator>
  covById: Map<CovenantId, Covenant>
  covMembers: Map<CovenantId, Operator[]>
}

export interface GraphNode {
  id: string
  type: 'op' | 'cov'
  role:
    | 'center'
    | 'center-cov'
    | 'primary-cov'
    | 'bridge-cov'
    | 'squad-cov'
    | 'squad-op'
    | 'squad-bridge-cand'
    | 'squad-cand'
    | 'shared-op'
    | 'member-op'
  key: string // 干员名或盟约 id
  label: string
  x: number
  y: number
  r: number
  pinned: boolean
  op?: Operator
  cov?: Covenant
  squadSlot?: number
  squadMeta?: SquadCovenantEntry
  bridgeCount?: number
  matchedCovs?: CovenantId[]
}

export interface GraphEdge {
  from: string
  to: string
  kind: 'center' | 'member' | 'shared' | 'bridge' | 'squad-active' | 'squad-pending'
  covKind: 'core' | 'extra'
}

export interface GraphPalette {
  isLight: boolean
  bg0: string
  bg1: string
  bg2: string
  fg0: string
  fg1: string
  fg2: string
  fg3: string
  line: string
  mint: string
  mintRgb: string
  gold: string
  goldRgb: string
  red: string
  redFg: string
  tiers: Record<Tier, string>
  fontUi: string
  fontTerm: string
}

export function readGraphPalette(): GraphPalette {
  const s = getComputedStyle(document.documentElement)
  const v = (k: string, fb: string) => s.getPropertyValue(k).trim() || fb
  const isLight = document.documentElement.dataset.scheme === 'light'
  return {
    isLight,
    bg0: v('--bg-0', '#0b0c0d'),
    bg1: v('--bg-1', '#131416'),
    bg2: v('--bg-2', '#1b1d20'),
    fg0: v('--fg-0', '#ffffff'),
    fg1: v('--fg-1', '#ecedee'),
    fg2: v('--fg-2', '#b4b8bc'),
    fg3: v('--fg-3', '#7d8287'),
    line: v('--line', '#303438'),
    mint: v('--mint', '#22e3b2'),
    mintRgb: v('--mint-rgb', '34 227 178'),
    gold: v('--gold', '#f3b322'),
    goldRgb: v('--gold-rgb', '243 179 34'),
    red: v('--red', '#e5484d'),
    redFg: v('--red-fg', '#f2b8ba'),
    tiers: {
      1: v('--tier-1', '#8c9094'),
      2: v('--tier-2', '#e4e6e8'),
      3: v('--tier-3', '#27d6a0'),
      4: v('--tier-4', '#22b0e3'),
      5: v('--tier-5', '#f2c315'),
      6: v('--tier-6', '#f27a12'),
    },
    fontUi: v('--font-ui', 'MiSans, "Microsoft YaHei UI", sans-serif'),
    fontTerm: v('--font-term', 'Bahnschrift, Consolas, sans-serif'),
  }
}

export function buildGraphData(operators: Operator[], covenants: Covenant[]): GraphData {
  const opByName = new Map(operators.map((o) => [o.name, o]))
  const covById = new Map(covenants.map((c) => [c.id, c]))
  const covMembers = new Map<CovenantId, Operator[]>()
  for (const c of covenants) covMembers.set(c.id, [])
  for (const o of operators) {
    for (const cid of [...o.core, ...o.extra]) {
      const list = covMembers.get(cid)
      if (list) list.push(o)
    }
  }
  for (const list of covMembers.values()) {
    list.sort((a, b) => a.tier - b.tier || Number(!!a.diy) - Number(!!b.diy))
  }
  return { operators, covenants, opByName, covById, covMembers }
}

/** 计算当前上阵编队（最多 8 人）的盟约激活进度与多盟约补齐候选 */
export function analyzeSquad(data: GraphData, opts: Pick<GraphOptions, 'squad' | 'banned' | 'hideBanned' | 'includeDiy'>): SquadAnalysis {
  const squadOps = opts.squad.map((n) => data.opByName.get(n)).filter((o): o is Operator => !!o)
  const squadSet = new Set(squadOps.map((o) => o.name))
  const byCov = new Map<CovenantId, Operator[]>()

  for (const op of squadOps) {
    for (const cid of [...op.core, ...op.extra]) {
      let arr = byCov.get(cid)
      if (!arr) byCov.set(cid, (arr = []))
      arr.push(op)
    }
  }

  // 调和（mani）在场 1 人即可使核心阵营激活人数 +1
  const hasHarmony = (byCov.get('mani')?.length ?? 0) >= 1
  const covenants: SquadCovenantEntry[] = []

  for (const [cid, members] of byCov) {
    const cov = data.covById.get(cid)
    if (!cov) continue
    const rawCount = members.length
    const harmonyBonus = hasHarmony && cov.kind === 'core' ? 1 : 0
    const effectiveCount = rawCount + harmonyBonus
    const activateCount = cov.thresholds[0] ?? 2
    const isSoloBroken = cid === 'solo' && rawCount > 1
    const activated = !isSoloBroken && effectiveCount >= activateCount
    const missing = isSoloBroken ? 0 : Math.max(0, activateCount - effectiveCount)
    covenants.push({ cov, members, rawCount, harmonyBonus, effectiveCount, activateCount, activated, isSoloBroken, missing })
  }

  covenants.sort(
    (a, b) =>
      Number(b.activated) - Number(a.activated) ||
      a.missing - b.missing ||
      b.effectiveCount - a.effectiveCount ||
      Number(b.cov.kind === 'core') - Number(a.cov.kind === 'core'),
  )

  const activeSet = new Set(covenants.map((c) => c.cov.id))
  const pendingSet = new Set(covenants.filter((c) => !c.activated && !c.isSoloBroken).map((c) => c.cov.id))
  const candidates: SquadCandidate[] = []

  if (activeSet.size) {
    for (const op of data.operators) {
      if (squadSet.has(op.name) || op.obtain) continue
      if (opts.hideBanned && opts.banned.has(op.name)) continue
      if (!opts.includeDiy && op.diy) continue
      const all = [...op.core, ...op.extra]
      const matchedCovs = all.filter((c) => activeSet.has(c))
      if (!matchedCovs.length) continue
      const fillsPending = matchedCovs.filter((c) => pendingSet.has(c))
      const banned = opts.banned.has(op.name)
      const score =
        (banned ? -100 : 0) +
        matchedCovs.length * 30 +
        fillsPending.length * 22 +
        (op.core.some((c) => activeSet.has(c)) ? 6 : 0) -
        op.tier * 0.5
      candidates.push({ op, matchedCovs, fillsPending, banned, score })
    }
    candidates.sort((a, b) => b.score - a.score || a.op.tier - b.op.tier)
  }

  return { squadOps, covenants, candidates, hasHarmony }
}

interface ImageEntry {
  img: HTMLImageElement
  loaded: boolean
}

const imageCache = new Map<string, ImageEntry>()

function loadImg(url: string, onLoad: () => void): ImageEntry {
  let e = imageCache.get(url)
  if (e) return e
  const img = new Image()
  e = { img, loaded: false }
  img.onload = () => {
    e!.loaded = true
    onLoad()
  }
  img.src = url
  imageCache.set(url, e)
  return e
}

function drawHex(ctx: CanvasRenderingContext2D, x: number, y: number, r: number) {
  ctx.beginPath()
  for (let i = 0; i < 6; i++) {
    const a = (Math.PI / 3) * i - Math.PI / 6
    const px = x + r * Math.cos(a)
    const py = y + r * Math.sin(a)
    if (i === 0) ctx.moveTo(px, py)
    else ctx.lineTo(px, py)
  }
  ctx.closePath()
}

function drawRoundRect(ctx: CanvasRenderingContext2D, x: number, y: number, w: number, h: number, r: number) {
  ctx.beginPath()
  ctx.moveTo(x + r, y)
  ctx.arcTo(x + w, y, x + w, y + h, r)
  ctx.arcTo(x + w, y + h, x, y + h, r)
  ctx.arcTo(x, y + h, x, y, r)
  ctx.arcTo(x, y, x + w, y, r)
  ctx.closePath()
}

/** 椭圆感知排斥：纵向额外预留名字胶囊高度，避免头像与文字互压 */
function deoverlap(nodes: GraphNode[], gapX = 26, gapY = 40, iterations = 34) {
  for (let it = 0; it < iterations; it++) {
    for (let i = 0; i < nodes.length; i++) {
      const a = nodes[i]
      for (let j = i + 1; j < nodes.length; j++) {
        const b = nodes[j]
        if (a.pinned && b.pinned) continue
        const dx = b.x - a.x
        const dy = b.y - a.y
        const reqX = a.r + b.r + gapX
        const reqY = a.r + b.r + gapY
        const nx = dx / reqX
        const ny = dy / reqY
        const d = Math.hypot(nx, ny)
        if (d < 1) {
          const safe = d || 0.01
          const push = (1 - safe) * 0.55
          const ux = (nx / safe) * reqX * push
          const uy = (ny / safe) * reqY * push
          if (!a.pinned && !b.pinned) {
            a.x -= ux * 0.5
            a.y -= uy * 0.5
            b.x += ux * 0.5
            b.y += uy * 0.5
          } else if (!a.pinned) {
            a.x -= ux
            a.y -= uy
          } else {
            b.x += ux
            b.y += uy
          }
        }
      }
    }
  }
}

function spreadAngles(items: { angle: number }[], minGap: number, passes = 20) {
  items.sort((a, b) => a.angle - b.angle)
  for (let p = 0; p < passes; p++) {
    for (let i = 0; i < items.length; i++) {
      const cur = items[i]
      const nxt = items[(i + 1) % items.length]
      let diff = nxt.angle - cur.angle
      if (i === items.length - 1) diff += Math.PI * 2
      if (diff < minGap) {
        const s = (minGap - diff) * 0.5
        cur.angle -= s
        nxt.angle += s
      }
    }
  }
}

export interface GraphCallbacks {
  onHover: (node: GraphNode | null, sx: number, sy: number) => void
  onClick: (node: GraphNode) => void
  onDoubleClick: (node: GraphNode) => void
  onContextMenu: (node: GraphNode, e: MouseEvent) => void
}

export class SynergyGraphCanvas {
  private ctx: CanvasRenderingContext2D
  private data: GraphData
  private opts: GraphOptions
  private palette: GraphPalette
  private cb: GraphCallbacks

  width = 800
  height = 560
  private dpr = 1
  private panX = 0
  private panY = 0
  private zoom = 1
  private minZoom = 0.24
  private hasCam = false
  private camAnim: {
    start: number
    duration: number
    fromZoom: number
    fromPanX: number
    fromPanY: number
    toZoom: number
    toPanX: number
    toPanY: number
  } | null = null

  nodes: GraphNode[] = []
  private nodeMap = new Map<string, GraphNode>()
  edges: GraphEdge[] = []
  private adj = new Map<string, Set<string>>()

  private hovered: GraphNode | null = null
  private dragged: GraphNode | null = null
  private panning = false
  private downPos = { sx: 0, sy: 0 }
  private lastPos = { sx: 0, sy: 0 }
  private moved = false
  private lastClickAt = 0
  private lastClickId = ''

  private raf = 0
  private dirty = true
  private ro: ResizeObserver
  private destroyed = false

  constructor(
    private canvas: HTMLCanvasElement,
    private stage: HTMLElement,
    data: GraphData,
    opts: GraphOptions,
    cb: GraphCallbacks,
  ) {
    this.ctx = canvas.getContext('2d')!
    this.data = data
    this.opts = opts
    this.cb = cb
    this.palette = readGraphPalette()

    this.bindEvents()
    this.resize()
    this.ro = new ResizeObserver(() => {
      this.resize()
      this.fitToView(false)
    })
    this.ro.observe(stage)
    this.loop()
  }

  destroy() {
    this.destroyed = true
    cancelAnimationFrame(this.raf)
    this.ro.disconnect()
  }

  refreshPalette() {
    this.palette = readGraphPalette()
    this.dirty = true
  }

  updateOptions(opts: GraphOptions, rebuildLayout: boolean, shouldFit = false) {
    this.opts = opts
    if (rebuildLayout) {
      this.rebuild(shouldFit)
    } else {
      this.dirty = true
    }
  }

  resize() {
    const r = this.stage.getBoundingClientRect()
    if (r.width < 10 || r.height < 10) return
    this.width = r.width
    this.height = r.height
    this.dpr = Math.min(window.devicePixelRatio || 1, 2)
    this.canvas.width = Math.round(this.width * this.dpr)
    this.canvas.height = Math.round(this.height * this.dpr)
    this.dirty = true
  }

  private screenToWorld(sx: number, sy: number) {
    return { x: (sx - this.panX) / this.zoom, y: (sy - this.panY) / this.zoom }
  }

  fitToView(animate = true) {
    if (!this.nodes.length) return
    let minX = Infinity
    let maxX = -Infinity
    let minY = Infinity
    let maxY = -Infinity
    for (const n of this.nodes) {
      const mx = n.r + 32
      const my = n.r + 30
      if (n.x - mx < minX) minX = n.x - mx
      if (n.x + mx > maxX) maxX = n.x + mx
      if (n.y - my < minY) minY = n.y - my
      if (n.y + my + 14 > maxY) maxY = n.y + my + 14
    }
    // 窄栏的摘要和图例会换行，按实际边界留出画布空间。
    const stage = this.stage.getBoundingClientRect()
    const topPad = this.stage.querySelector('.hud')!.getBoundingClientRect().bottom - stage.top + 8
    const bottomPad = stage.bottom - this.stage.querySelector('.ltog')!.getBoundingClientRect().top + 8
    const sidePad = this.width < 520 ? 12 : 48
    const bw = Math.max(maxX - minX, 200)
    const bh = Math.max(maxY - minY, 200)
    const aw = this.width - sidePad * 2
    const ah = this.height - topPad - bottomPad
    if (aw <= 0 || ah <= 0) return
    const targetZoom = Math.min(1.2, aw / bw, ah / bh)
    this.minZoom = Math.min(0.24, targetZoom)
    const cx = (minX + maxX) / 2
    const cy = (minY + maxY) / 2
    const targetPanX = sidePad + aw / 2 - cx * targetZoom
    const targetPanY = topPad + ah / 2 - cy * targetZoom

    const reduced = matchMedia('(prefers-reduced-motion: reduce)').matches
    if (!animate || !this.hasCam || reduced) {
      this.camAnim = null
      this.zoom = targetZoom
      this.panX = targetPanX
      this.panY = targetPanY
      this.hasCam = true
      this.dirty = true
      return
    }
    this.camAnim = {
      start: performance.now(),
      duration: 220,
      fromZoom: this.zoom,
      fromPanX: this.panX,
      fromPanY: this.panY,
      toZoom: targetZoom,
      toPanX: targetPanX,
      toPanY: targetPanY,
    }
    this.dirty = true
  }

  zoomAt(factor: number, sx = this.width / 2, sy = this.height / 2) {
    this.camAnim = null
    const before = this.screenToWorld(sx, sy)
    this.zoom = Math.max(this.minZoom, Math.min(2.6, this.zoom * factor))
    this.panX = sx - before.x * this.zoom
    this.panY = sy - before.y * this.zoom
    this.dirty = true
  }

  private addNode(n: GraphNode) {
    this.nodes.push(n)
    this.nodeMap.set(n.id, n)
    return n
  }

  private addEdge(from: string, to: string, kind: GraphEdge['kind'], covKind: 'core' | 'extra') {
    if (!this.nodeMap.has(from) || !this.nodeMap.has(to)) return
    this.edges.push({ from, to, kind, covKind })
  }

  private allowOp(op: Operator, forceKeep?: string): boolean {
    if (op.name === forceKeep) return true
    if (op.obtain) return false
    if (!this.opts.includeDiy && op.diy) return false
    if (this.opts.hideBanned && this.opts.banned.has(op.name)) return false
    return true
  }

  rebuild(shouldFit = true) {
    this.nodes = []
    this.nodeMap.clear()
    this.edges = []
    this.adj.clear()
    this.hovered = null
    this.cb.onHover(null, 0, 0)

    if (this.opts.mode === 'squad') {
      this.buildSquad()
    } else if (this.opts.mode === 'ego') {
      this.buildEgo()
    } else {
      this.buildCovenant()
    }

    for (const n of this.nodes) this.adj.set(n.id, new Set())
    for (const e of this.edges) {
      this.adj.get(e.from)?.add(e.to)
      this.adj.get(e.to)?.add(e.from)
    }

    if (shouldFit) {
      this.fitToView()
    } else {
      this.dirty = true
    }
  }

  private buildSquad() {
    const { squadOps, covenants, candidates } = analyzeSquad(this.data, this.opts)
    if (!squadOps.length) return

    const nOps = squadOps.length
    const innerR = nOps === 1 ? 0 : nOps === 2 ? 95 : nOps <= 4 ? 126 : 154
    squadOps.forEach((op, i) => {
      const ang = nOps === 2 ? (i === 0 ? Math.PI : 0) : (Math.PI * 2 * i) / nOps - Math.PI / 2
      this.addNode({
        id: `op:${op.name}`,
        type: 'op',
        role: 'squad-op',
        key: op.name,
        label: op.name,
        op,
        squadSlot: i + 1,
        x: Math.cos(ang) * innerR,
        y: Math.sin(ang) * innerR,
        r: nOps <= 4 ? 30 : 27,
        pinned: true,
      })
    })

    const covItems = covenants.map((entry, idx) => {
      let sx = 0
      let sy = 0
      for (const m of entry.members) {
        const mn = this.nodeMap.get(`op:${m.name}`)
        if (mn) {
          sx += mn.x
          sy += mn.y
        }
      }
      const ax = entry.members.length ? sx / entry.members.length : 0
      const ay = entry.members.length ? sy / entry.members.length : 0
      const angle =
        Math.hypot(ax, ay) > 8 ? Math.atan2(ay, ax) : (Math.PI * 2 * idx) / Math.max(covenants.length, 1) - Math.PI / 2
      return { entry, angle }
    })
    if (covItems.length > 1) spreadAngles(covItems, Math.min(0.55, (Math.PI * 2) / Math.max(covItems.length + 0.5, 4)))

    const baseR = nOps <= 2 ? 230 : 288
    const covRx = baseR * 1.15
    const covRy = baseR * 0.88
    for (const { entry, angle } of covItems) {
      const cid = `cov:${entry.cov.id}`
      this.addNode({
        id: cid,
        type: 'cov',
        role: 'squad-cov',
        key: entry.cov.id,
        label: entry.cov.name,
        cov: entry.cov,
        squadMeta: entry,
        x: Math.cos(angle) * covRx,
        y: Math.sin(angle) * covRy,
        r: entry.activated ? 33 : 28,
        pinned: true,
      })
      for (const m of entry.members) {
        this.addEdge(`op:${m.name}`, cid, entry.activated ? 'squad-active' : 'squad-pending', entry.cov.kind)
      }
    }

    if (this.opts.squadShowCandidates && candidates.length) {
      const pool = this.opts.squadOnlyMultiBridge ? candidates.filter((c) => c.matchedCovs.length >= 2) : candidates
      const picked = pool.slice(0, 24)
      const placed = picked.map((item, idx) => {
        let sx = 0
        let sy = 0
        for (const cid of item.matchedCovs) {
          const hn = this.nodeMap.get(`cov:${cid}`)
          if (hn) {
            sx += hn.x
            sy += hn.y
          }
        }
        const ax = sx / Math.max(item.matchedCovs.length, 1)
        const ay = sy / Math.max(item.matchedCovs.length, 1)
        const angle = Math.hypot(ax, ay) > 5 ? Math.atan2(ay, ax) : (Math.PI * 2 * idx) / picked.length
        return { item, angle: angle + ((idx % 3) - 1) * 0.02 }
      })
      if (placed.length > 1) spreadAngles(placed, (Math.PI * 2) / Math.max(placed.length + 1, 13))

      const rx1 = covRx + 170
      const ry1 = covRy + 124
      const rx2 = covRx + 240
      const ry2 = covRy + 176
      placed.forEach(({ item, angle }, idx) => {
        const isMulti = item.matchedCovs.length >= 2
        const outer = !isMulti && idx % 2 === 1
        const rx = isMulti ? rx1 : outer ? rx2 : rx1 + 16
        const ry = isMulti ? ry1 : outer ? ry2 : ry1 + 12
        const oid = `op:${item.op.name}`
        this.addNode({
          id: oid,
          type: 'op',
          role: isMulti ? 'squad-bridge-cand' : 'squad-cand',
          key: item.op.name,
          label: item.op.name,
          op: item.op,
          bridgeCount: item.matchedCovs.length,
          matchedCovs: item.matchedCovs,
          x: Math.cos(angle) * rx,
          y: Math.sin(angle) * ry,
          r: isMulti ? 24 : 20,
          pinned: false,
        })
        for (const cid of item.matchedCovs) {
          const cov = this.data.covById.get(cid)
          this.addEdge(oid, `cov:${cid}`, isMulti ? 'shared' : 'bridge', cov?.kind ?? 'extra')
        }
      })
      deoverlap(this.nodes, 26, 40, 34)
    }
  }

  private buildEgo() {
    const center = this.data.opByName.get(this.opts.centerOp) ?? this.data.operators[0]
    if (!center) return

    const centerId = `op:${center.name}`
    this.addNode({
      id: centerId,
      type: 'op',
      role: 'center',
      key: center.name,
      label: center.name,
      op: center,
      x: 0,
      y: 0,
      r: 38,
      pinned: true,
    })

    const primary = [...center.core, ...center.extra]
    const primarySet = new Set(primary)
    const hubCount = primary.length
    const hubR = hubCount === 2 ? 210 : hubCount === 1 ? 168 : 220
    const hubAngles: number[] = []

    primary.forEach((cid, i) => {
      const ang = hubCount === 1 ? 0 : hubCount === 2 ? (i === 0 ? Math.PI : 0) : (Math.PI * 2 * i) / hubCount - Math.PI / 2
      hubAngles.push(ang)
      const cov = this.data.covById.get(cid)
      if (!cov) return
      const hid = `cov:${cid}`
      this.addNode({
        id: hid,
        type: 'cov',
        role: 'primary-cov',
        key: cid,
        label: cov.name,
        cov,
        x: Math.cos(ang) * hubR,
        y: Math.sin(ang) * hubR,
        r: 32,
        pinned: true,
      })
      this.addEdge(centerId, hid, 'center', cov.kind)
    })

    const opLinks = new Map<string, CovenantId[]>()
    for (const cid of primary) {
      for (const m of this.data.covMembers.get(cid) ?? []) {
        if (m.name === center.name || !this.allowOp(m, center.name)) continue
        let list = opLinks.get(m.name)
        if (!list) opLinks.set(m.name, (list = []))
        list.push(cid)
      }
    }

    const shared: { op: Operator; covs: CovenantId[] }[] = []
    const buckets = new Map<CovenantId, Operator[]>(primary.map((c) => [c, []]))
    for (const [name, covs] of opLinks) {
      const op = this.data.opByName.get(name)!
      if (covs.length >= 2) shared.push({ op, covs })
      else buckets.get(covs[0])!.push(op)
    }

    shared.sort((a, b) => a.op.tier - b.op.tier)
    shared.forEach(({ op, covs }, idx) => {
      let mx = 0
      let my = 0
      for (const c of covs) {
        const hn = this.nodeMap.get(`cov:${c}`)
        if (hn) {
          mx += hn.x
          my += hn.y
        }
      }
      mx /= covs.length
      my /= covs.length
      const sign = idx % 2 === 0 ? -1 : 1
      const step = Math.floor(idx / 2) + 1
      const oid = `op:${op.name}`
      this.addNode({
        id: oid,
        type: 'op',
        role: 'shared-op',
        key: op.name,
        label: op.name,
        op,
        x: mx + (hubCount === 2 ? ((idx % 3) - 1) * 18 : 0),
        y: my + sign * (135 + (step - 1) * 76),
        r: 24,
        pinned: false,
      })
      for (const c of covs) this.addEdge(`cov:${c}`, oid, 'shared', this.data.covById.get(c)?.kind ?? 'extra')
    })

    const teammates: GraphNode[] = []
    primary.forEach((cid, hIdx) => {
      const hub = this.nodeMap.get(`cov:${cid}`)
      if (!hub) return
      const list = (buckets.get(cid) ?? []).sort((a, b) => a.tier - b.tier)
      const baseAngle = hubAngles[hIdx]
      const twoRings = list.length > 7
      const innerN = twoRings ? Math.floor(list.length * 0.44) : list.length
      const outerN = list.length - innerN
      const maxSpread = hubCount === 1 ? Math.PI * 1.5 : hubCount === 2 ? Math.PI * 1.02 : Math.PI * 0.72

      list.forEach((op, i) => {
        const outer = twoRings && i >= innerN
        const pos = outer ? i - innerN : i
        const total = outer ? outerN : innerN
        const spread = Math.min(maxSpread, Math.max(0.55, (total - 1) * (outer ? 0.34 : 0.44)))
        const frac = total <= 1 ? 0 : pos / (total - 1) - 0.5
        const dirSign = Math.cos(baseAngle) < -0.1 ? -1 : 1
        const ang = baseAngle + frac * spread * dirSign
        const dist = outer ? 295 : 184
        const oid = `op:${op.name}`
        const n = this.addNode({
          id: oid,
          type: 'op',
          role: 'member-op',
          key: op.name,
          label: op.name,
          op,
          x: hub.x + Math.cos(ang) * dist,
          y: hub.y + Math.sin(ang) * dist,
          r: 22,
          pinned: false,
        })
        teammates.push(n)
        this.addEdge(hub.id, oid, 'member', this.data.covById.get(cid)?.kind ?? 'extra')
      })
    })

    deoverlap(this.nodes, 26, 40, 36)

    if (this.opts.showBridges) {
      const bridgeMap = new Map<CovenantId, GraphNode[]>()
      const allOps = [...teammates, ...shared.map((s) => this.nodeMap.get(`op:${s.op.name}`)!).filter(Boolean)]
      for (const opNode of allOps) {
        const op = opNode.op!
        for (const cid of [...op.core, ...op.extra]) {
          if (primarySet.has(cid)) continue
          let arr = bridgeMap.get(cid)
          if (!arr) bridgeMap.set(cid, (arr = []))
          arr.push(opNode)
        }
      }
      const bridges = [...bridgeMap.entries()].map(([cid, list]) => {
        let sx = 0
        let sy = 0
        for (const n of list) {
          sx += n.x
          sy += n.y
        }
        return { cid, list, angle: Math.atan2(sy / list.length, sx / list.length) }
      })
      if (bridges.length > 1) spreadAngles(bridges, Math.min(0.32, (Math.PI * 2) / Math.max(bridges.length + 2, 10)))

      const rx = hubCount === 2 ? 670 : 550
      const ry = hubCount === 2 ? 455 : 500
      for (const b of bridges) {
        const cov = this.data.covById.get(b.cid)
        if (!cov) continue
        const bid = `cov:${b.cid}`
        this.addNode({
          id: bid,
          type: 'cov',
          role: 'bridge-cov',
          key: b.cid,
          label: cov.name,
          cov,
          x: Math.cos(b.angle) * rx,
          y: Math.sin(b.angle) * ry,
          r: 22,
          pinned: false,
        })
        for (const opNode of b.list) this.addEdge(opNode.id, bid, 'bridge', cov.kind)
      }
      deoverlap(this.nodes, 24, 38, 24)
    }
  }

  private buildCovenant() {
    const cov = this.data.covById.get(this.opts.centerCov) ?? this.data.covenants[0]
    if (!cov) return
    const cid = `cov:${cov.id}`
    this.addNode({
      id: cid,
      type: 'cov',
      role: 'center-cov',
      key: cov.id,
      label: cov.name,
      cov,
      x: 0,
      y: 0,
      r: 42,
      pinned: true,
    })

    const members = (this.data.covMembers.get(cov.id) ?? []).filter((o) => this.allowOp(o))
    const twoRings = members.length > 12
    const innerN = twoRings ? Math.floor(members.length * 0.42) : members.length
    const outerN = members.length - innerN
    const opNodes: GraphNode[] = []

    members.forEach((op, idx) => {
      const outer = twoRings && idx >= innerN
      const count = outer ? outerN : innerN
      const pos = outer ? idx - innerN : idx
      const ang = (Math.PI * 2 * pos) / Math.max(count, 1) - Math.PI / 2 + (outer ? Math.PI / Math.max(count, 1) : 0)
      const dist = outer ? 275 : 176
      const oid = `op:${op.name}`
      const n = this.addNode({
        id: oid,
        type: 'op',
        role: 'member-op',
        key: op.name,
        label: op.name,
        op,
        x: Math.cos(ang) * dist,
        y: Math.sin(ang) * dist,
        r: 23,
        pinned: false,
      })
      opNodes.push(n)
      this.addEdge(cid, oid, 'center', cov.kind)
    })

    if (this.opts.showBridges) {
      const bridgeMap = new Map<CovenantId, GraphNode[]>()
      for (const n of opNodes) {
        for (const other of [...n.op!.core, ...n.op!.extra]) {
          if (other === cov.id) continue
          let arr = bridgeMap.get(other)
          if (!arr) bridgeMap.set(other, (arr = []))
          arr.push(n)
        }
      }
      const bridges = [...bridgeMap.entries()].map(([id, list]) => {
        let sx = 0
        let sy = 0
        for (const n of list) {
          sx += n.x
          sy += n.y
        }
        return { id, list, angle: Math.atan2(sy / list.length, sx / list.length) }
      })
      if (bridges.length > 1) spreadAngles(bridges, Math.min(0.3, (Math.PI * 2) / Math.max(bridges.length + 1, 8)))

      const br = twoRings ? 420 : 340
      for (const b of bridges) {
        const bc = this.data.covById.get(b.id)
        if (!bc) continue
        const bid = `cov:${b.id}`
        this.addNode({
          id: bid,
          type: 'cov',
          role: 'bridge-cov',
          key: b.id,
          label: bc.name,
          cov: bc,
          x: Math.cos(b.angle) * br,
          y: Math.sin(b.angle) * br,
          r: 24,
          pinned: false,
        })
        for (const n of b.list) this.addEdge(n.id, bid, 'bridge', bc.kind)
      }
    }

    deoverlap(this.nodes, 24, 36, 26)
  }

  private loop() {
    if (this.destroyed) return
    if (this.camAnim) {
      const t = Math.min(1, (performance.now() - this.camAnim.start) / this.camAnim.duration)
      const ease = 1 - Math.pow(1 - t, 3)
      this.zoom = this.camAnim.fromZoom + (this.camAnim.toZoom - this.camAnim.fromZoom) * ease
      this.panX = this.camAnim.fromPanX + (this.camAnim.toPanX - this.camAnim.fromPanX) * ease
      this.panY = this.camAnim.fromPanY + (this.camAnim.toPanY - this.camAnim.fromPanY) * ease
      if (t >= 1) this.camAnim = null
      this.dirty = true
    }
    if (this.dirty) {
      this.draw()
      this.dirty = false
    }
    this.raf = requestAnimationFrame(() => this.loop())
  }

  private draw() {
    const ctx = this.ctx
    const pal = this.palette
    ctx.save()
    ctx.scale(this.dpr, this.dpr)
    ctx.clearRect(0, 0, this.width, this.height)

    ctx.save()
    ctx.translate(this.panX, this.panY)
    ctx.scale(this.zoom, this.zoom)

    // 淡辅助轨道圈
    if (this.nodes.length) {
      ctx.save()
      ctx.strokeStyle = `rgb(${pal.mintRgb} / 0.09)`
      ctx.lineWidth = 1 / this.zoom
      ctx.setLineDash([5 / this.zoom, 7 / this.zoom])
      if (this.opts.mode === 'squad') {
        for (const [rx, ry] of [
          [154, 154],
          [332, 254],
          [530, 405],
        ]) {
          ctx.beginPath()
          ctx.ellipse(0, 0, rx, ry, 0, 0, Math.PI * 2)
          ctx.stroke()
        }
      } else {
        const rings = this.opts.mode === 'ego' ? [210, 415, 610] : [176, 275, 420]
        for (const rr of rings) {
          ctx.beginPath()
          ctx.arc(0, 0, rr, 0, Math.PI * 2)
          ctx.stroke()
        }
      }
      ctx.restore()
    }

    const hover = this.hovered
    const hoverAdj = hover ? this.adj.get(hover.id) : null
    const tf = this.opts.tierFilter

    const isLit = (n: GraphNode) => {
      if (hover) return n.id === hover.id || !!hoverAdj?.has(n.id)
      if (tf !== null && n.type === 'op') return n.op?.tier === tf || n.role === 'center' || n.role === 'squad-op'
      return true
    }

    // 1. 连线
    for (const e of this.edges) {
      const a = this.nodeMap.get(e.from)
      const b = this.nodeMap.get(e.to)
      if (!a || !b) continue

      const touchesHover = !!hover && (e.from === hover.id || e.to === hover.id)
      const dimHover = !!hover && !touchesHover
      const dimTier =
        !hover &&
        tf !== null &&
        ((a.type === 'op' && a.op?.tier !== tf && a.role !== 'center' && a.role !== 'squad-op') ||
          (b.type === 'op' && b.op?.tier !== tf && b.role !== 'center' && b.role !== 'squad-op'))

      const isBridge = e.kind === 'bridge'
      const isStrong = e.kind === 'center' || e.kind === 'shared' || e.kind === 'squad-active'
      const isCore = e.covKind === 'core'

      ctx.save()
      ctx.globalAlpha = dimHover
        ? 0.07
        : dimTier
        ? 0.14
        : touchesHover
        ? 0.92
        : isBridge
        ? 0.25
        : isStrong
        ? 0.8
        : 0.48

      if (touchesHover) {
        ctx.strokeStyle = isCore ? pal.gold : pal.mint
        ctx.lineWidth = (isStrong ? 3.1 : 2.1) / Math.sqrt(this.zoom)
      } else if (e.kind === 'squad-active') {
        ctx.strokeStyle = isCore ? pal.gold : pal.mint
        ctx.lineWidth = 2.9
      } else if (e.kind === 'squad-pending') {
        ctx.strokeStyle = pal.fg3
        ctx.lineWidth = 1.9
        ctx.setLineDash([6, 4])
      } else if (e.kind === 'shared') {
        ctx.strokeStyle = pal.gold
        ctx.lineWidth = 2.4
      } else if (e.kind === 'center') {
        ctx.strokeStyle = isCore ? pal.gold : pal.mint
        ctx.lineWidth = 2.6
      } else if (isBridge) {
        ctx.strokeStyle = isCore ? `rgb(${pal.goldRgb} / 0.72)` : `rgb(${pal.mintRgb} / 0.65)`
        ctx.lineWidth = 1.2
        ctx.setLineDash([4, 4])
      } else {
        ctx.strokeStyle = isCore ? `rgb(${pal.goldRgb} / 0.65)` : `rgb(${pal.mintRgb} / 0.6)`
        ctx.lineWidth = 1.5
      }

      const mx = (a.x + b.x) / 2
      const my = (a.y + b.y) / 2
      const dx = b.x - a.x
      const dy = b.y - a.y
      const cf = isBridge ? 0.1 : isStrong ? 0 : 0.055
      ctx.beginPath()
      ctx.moveTo(a.x, a.y)
      ctx.quadraticCurveTo(mx - dy * cf, my + dx * cf, b.x, b.y)
      ctx.stroke()
      ctx.restore()
    }

    // 2. 节点
    const zRank: Record<GraphNode['role'], number> = {
      'bridge-cov': 1,
      'squad-cand': 2,
      'member-op': 3,
      'squad-bridge-cand': 4,
      'shared-op': 4,
      'squad-cov': 6,
      'primary-cov': 6,
      'center-cov': 7,
      'squad-op': 8,
      center: 9,
    }
    const sorted = [...this.nodes].sort((a, b) => zRank[a.role] - zRank[b.role])

    for (const node of sorted) {
      const lit = isLit(node)
      const isHover = hover?.id === node.id
      const isSelected = node.type === 'op' && node.key === this.opts.selectedOp

      ctx.save()
      if (!lit) ctx.globalAlpha = 0.16
      if (node.type === 'cov') this.drawCovNode(ctx, node, isHover)
      else this.drawOpNode(ctx, node, isHover, isSelected)
      ctx.restore()
    }

    ctx.restore()
    ctx.restore()
  }

  private covStats(cid: CovenantId) {
    const all = this.data.covMembers.get(cid) ?? []
    const members = all.filter((o) => !o.obtain && (this.opts.includeDiy || !o.diy))
    let banned = 0
    for (const o of members) if (this.opts.banned.has(o.name)) banned++
    return { total: members.length, banned, avail: members.length - banned, incomplete: banned > 0 || this.opts.incompleteCovs.has(cid) }
  }

  private drawCovNode(ctx: CanvasRenderingContext2D, node: GraphNode, isHover: boolean) {
    const pal = this.palette
    const cov = node.cov!
    const isCore = cov.kind === 'core'
    const st = this.covStats(cov.id)
    const sq = node.squadMeta
    const accent = sq
      ? sq.activated
        ? isCore
          ? pal.gold
          : pal.mint
        : sq.isSoloBroken
        ? pal.red
        : pal.fg3
      : isCore
      ? pal.gold
      : pal.mint
    const r = node.r

    if (node.role === 'primary-cov' || node.role === 'center-cov' || (sq && sq.activated) || isHover) {
      ctx.save()
      ctx.shadowColor = st.incomplete && !sq ? pal.red : accent
      ctx.shadowBlur = isHover ? 22 : 14
      drawHex(ctx, node.x, node.y, r + 2)
      ctx.strokeStyle = st.incomplete && !sq ? pal.red : accent
      ctx.lineWidth = isHover ? 2.5 : 1.8
      ctx.stroke()
      ctx.restore()
    }

    drawHex(ctx, node.x, node.y, r)
    ctx.fillStyle = pal.isLight ? pal.bg1 : pal.bg2
    ctx.fill()
    ctx.save()
    if (sq && !sq.activated) ctx.setLineDash([5, 3])
    ctx.strokeStyle = st.incomplete && !sq ? pal.red : accent
    ctx.lineWidth = node.role === 'bridge-cov' ? 1.6 : 2.3
    ctx.stroke()
    ctx.restore()

    const img = loadImg(asset.bond(cov.id), () => (this.dirty = true))
    if (img.loaded) {
      const sz = r * 1.15
      ctx.drawImage(img.img, node.x - sz / 2, node.y - sz / 2, sz, sz)
    }

    let text: string
    if (sq) {
      const tag = sq.isSoloBroken
        ? `冲突(${sq.rawCount})`
        : sq.activated
        ? `✓ ${sq.effectiveCount}/${sq.activateCount}`
        : `${sq.effectiveCount}/${sq.activateCount} 差${sq.missing}`
      text = `${cov.name} · ${tag}`
    } else {
      const cnt = st.banned > 0 ? `${st.avail}/${st.total}` : `${st.total}人`
      const showCnt = node.role !== 'bridge-cov' || isHover || this.zoom > 0.72
      text = showCnt ? `${cov.name} · ${cnt}` : cov.name
    }

    const zs = Math.min(1.4, Math.max(0.95, 1 / Math.pow(this.zoom, 0.36)))
    const fs = (node.role === 'bridge-cov' ? 11 : 12.2) * zs
    ctx.font = `700 ${fs.toFixed(1)}px ${pal.fontUi}`
    const pw = ctx.measureText(text).width + 12 * zs
    const ph = Math.round(19 * zs)
    const px = node.x - pw / 2
    const py = node.y + r + 5

    drawRoundRect(ctx, px, py, pw, ph, 4)
    ctx.fillStyle = pal.bg0
    ctx.globalAlpha *= 0.92
    ctx.fill()
    ctx.globalAlpha = 1
    ctx.strokeStyle = st.incomplete && !sq ? pal.red : accent
    ctx.lineWidth = 1
    ctx.stroke()

    ctx.fillStyle = st.incomplete && !sq ? pal.redFg : sq && !sq.activated ? pal.fg2 : isCore ? pal.gold : pal.mint
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    ctx.fillText(text, node.x, py + ph / 2 + 0.5)
  }

  private drawOpNode(ctx: CanvasRenderingContext2D, node: GraphNode, isHover: boolean, isSelected: boolean) {
    const pal = this.palette
    const op = node.op!
    const banned = this.opts.banned.has(op.name)
    const tracked = this.opts.tracked.has(op.name)
    const tierCol = pal.tiers[op.tier]
    const r = node.r
    const isSquadOp = node.role === 'squad-op'

    if (node.role === 'center' || isSquadOp || isSelected || isHover || tracked) {
      ctx.save()
      ctx.beginPath()
      ctx.arc(node.x, node.y, r + (node.role === 'center' ? 7 : isSquadOp ? 6 : 4.5), 0, Math.PI * 2)
      ctx.strokeStyle = banned ? pal.red : isSelected || node.role === 'center' || isSquadOp ? pal.mint : tracked ? pal.gold : pal.fg0
      ctx.lineWidth = node.role === 'center' || isSquadOp ? 2.2 : 1.6
      if (node.role === 'center') ctx.setLineDash([8, 5])
      ctx.shadowColor = banned ? pal.red : pal.mint
      ctx.shadowBlur = isHover || isSelected ? 14 : 9
      ctx.stroke()
      ctx.restore()
    }

    ctx.save()
    ctx.beginPath()
    ctx.arc(node.x, node.y, r, 0, Math.PI * 2)
    ctx.closePath()
    ctx.fillStyle = pal.bg0
    ctx.fill()
    ctx.clip()

    const img = loadImg(asset.operator(op.name), () => (this.dirty = true))
    if (img.loaded) {
      if (banned) ctx.filter = 'grayscale(100%) brightness(42%)'
      ctx.drawImage(img.img, node.x - r, node.y - r, r * 2, r * 2)
      ctx.filter = 'none'
    }

    if (banned) {
      ctx.strokeStyle = pal.red
      ctx.lineWidth = Math.max(2.4, r * 0.13)
      const d = r * 0.55
      ctx.beginPath()
      ctx.moveTo(node.x - d, node.y - d)
      ctx.lineTo(node.x + d, node.y + d)
      ctx.moveTo(node.x + d, node.y - d)
      ctx.lineTo(node.x - d, node.y + d)
      ctx.stroke()
    }
    ctx.restore()

    ctx.beginPath()
    ctx.arc(node.x, node.y, r, 0, Math.PI * 2)
    ctx.strokeStyle = banned ? pal.red : tierCol
    ctx.lineWidth = node.role === 'center' ? 3.4 : node.role === 'shared-op' ? 2.8 : 2.2
    ctx.stroke()

    // 等阶气泡
    const bx = node.x - r * 0.72
    const by = node.y - r * 0.72
    const br = node.role === 'center' ? 10.5 : 8.2
    ctx.beginPath()
    ctx.arc(bx, by, br, 0, Math.PI * 2)
    ctx.fillStyle = pal.bg0
    ctx.fill()
    ctx.strokeStyle = tierCol
    ctx.lineWidth = 1.4
    ctx.stroke()
    ctx.fillStyle = tierCol
    ctx.font = `700 ${node.role === 'center' ? 10.5 : 9}px ${pal.fontTerm}`
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    ctx.fillText(String(op.tier), bx, by + 0.5)

    // 右上角标：上阵序位 / 多盟约桥梁 / 双同源
    if (node.role === 'squad-op') {
      const sx = node.x + r * 0.72
      const sy = node.y - r * 0.72
      ctx.beginPath()
      ctx.arc(sx, sy, 8.2, 0, Math.PI * 2)
      ctx.fillStyle = pal.mint
      ctx.fill()
      ctx.fillStyle = '#06231b'
      ctx.font = `700 9px ${pal.fontTerm}`
      ctx.fillText(String(node.squadSlot ?? '✓'), sx, sy + 0.5)
    } else if (node.role === 'squad-bridge-cand') {
      const sx = node.x + r * 0.72
      const sy = node.y - r * 0.72
      ctx.beginPath()
      ctx.arc(sx, sy, 8.2, 0, Math.PI * 2)
      ctx.fillStyle = pal.gold
      ctx.fill()
      ctx.fillStyle = '#2a1d02'
      ctx.font = `700 8.5px ${pal.fontTerm}`
      ctx.fillText(`+${node.bridgeCount}`, sx, sy + 0.5)
    } else if (node.role === 'shared-op') {
      const sx = node.x + r * 0.72
      const sy = node.y - r * 0.72
      ctx.beginPath()
      ctx.arc(sx, sy, 6.5, 0, Math.PI * 2)
      ctx.fillStyle = pal.gold
      ctx.fill()
      ctx.fillStyle = '#2a1d02'
      ctx.font = `700 8px ${pal.fontUi}`
      ctx.fillText('双', sx, sy + 0.5)
    }

    const zs = Math.min(1.4, Math.max(0.95, 1 / Math.pow(this.zoom, 0.36)))
    const label = node.role === 'center' ? `${op.name} · ${op.tier}本` : op.name
    const fs = (node.role === 'center' ? 12.6 : isSquadOp ? 11.8 : 11) * zs
    ctx.font = `${node.role === 'center' || isSquadOp ? '700' : '600'} ${fs.toFixed(1)}px ${pal.fontUi}`
    const pw = ctx.measureText(label).width + 10 * zs
    const ph = Math.round((node.role === 'center' ? 20 : 17) * zs)
    const px = node.x - pw / 2
    const py = node.y + r + 4

    drawRoundRect(ctx, px, py, pw, ph, 4)
    ctx.fillStyle = banned ? 'rgba(69, 10, 10, 0.92)' : pal.bg0
    ctx.fill()
    if (isSelected || node.role === 'center' || isHover) {
      ctx.strokeStyle = banned ? pal.red : pal.mint
      ctx.lineWidth = 1
      ctx.stroke()
    }
    ctx.fillStyle = banned ? pal.redFg : pal.fg1
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    ctx.fillText(label, node.x, py + ph / 2 + 0.5)
  }

  private hitTest(sx: number, sy: number): GraphNode | null {
    const w = this.screenToWorld(sx, sy)
    for (let i = this.nodes.length - 1; i >= 0; i--) {
      const n = this.nodes[i]
      if (Math.hypot(w.x - n.x, w.y - n.y) <= n.r + 5) return n
    }
    return null
  }

  private bindEvents() {
    const pos = (e: PointerEvent | MouseEvent | WheelEvent) => {
      const r = this.canvas.getBoundingClientRect()
      return { sx: e.clientX - r.left, sy: e.clientY - r.top }
    }

    this.canvas.addEventListener('pointerdown', (e) => {
      if (e.button !== 0) return
      this.camAnim = null
      const p = pos(e)
      this.downPos = p
      this.lastPos = p
      this.moved = false
      const hit = this.hitTest(p.sx, p.sy)
      if (hit) this.dragged = hit
      else {
        this.panning = true
        this.stage.classList.add('dragging')
      }
      this.canvas.setPointerCapture(e.pointerId)
    })

    this.canvas.addEventListener('pointermove', (e) => {
      const p = pos(e)
      if (this.dragged) {
        if (Math.hypot(p.sx - this.downPos.sx, p.sy - this.downPos.sy) > 4) this.moved = true
        if (this.moved) {
          const w = this.screenToWorld(p.sx, p.sy)
          this.dragged.x = w.x
          this.dragged.y = w.y
          this.cb.onHover(null, 0, 0)
          this.dirty = true
        }
        return
      }
      if (this.panning) {
        if (Math.hypot(p.sx - this.downPos.sx, p.sy - this.downPos.sy) > 3) this.moved = true
        this.panX += p.sx - this.lastPos.sx
        this.panY += p.sy - this.lastPos.sy
        this.lastPos = p
        this.cb.onHover(null, 0, 0)
        this.dirty = true
        return
      }
      const hit = this.hitTest(p.sx, p.sy)
      if (hit !== this.hovered) {
        this.hovered = hit
        this.stage.classList.toggle('pointer', !!hit)
        this.dirty = true
      }
      this.cb.onHover(hit, p.sx, p.sy)
    })

    this.canvas.addEventListener('pointerup', (e) => {
      const target = this.dragged
      const wasMoved = this.moved
      this.dragged = null
      this.panning = false
      this.stage.classList.remove('dragging')
      try {
        this.canvas.releasePointerCapture(e.pointerId)
      } catch {
        // ignore
      }
      if (!wasMoved && target) {
        const now = Date.now()
        const isDbl = now - this.lastClickAt < 340 && this.lastClickId === target.id
        this.lastClickAt = now
        this.lastClickId = target.id
        if (isDbl) this.cb.onDoubleClick(target)
        else this.cb.onClick(target)
      }
    })

    this.canvas.addEventListener('pointerleave', () => {
      if (!this.dragged && !this.panning) {
        this.hovered = null
        this.cb.onHover(null, 0, 0)
        this.dirty = true
      }
    })

    this.canvas.addEventListener('contextmenu', (e) => {
      const p = pos(e)
      const hit = this.hitTest(p.sx, p.sy)
      if (hit) {
        e.preventDefault()
        this.cb.onContextMenu(hit, e)
      }
    })

    this.canvas.addEventListener(
      'wheel',
      (e) => {
        e.preventDefault()
        const p = pos(e)
        this.zoomAt(e.deltaY < 0 ? 1.12 : 1 / 1.12, p.sx, p.sy)
      },
      { passive: false },
    )
  }
}
