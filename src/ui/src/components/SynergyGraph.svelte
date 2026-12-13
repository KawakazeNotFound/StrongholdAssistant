<script module lang="ts">
  // 切换图鉴子页后保留当前网图模式、中心节点和已编入的 8 人草案
  import type { CovenantId, Tier } from '../lib/api'
  import type { GraphMode } from '../lib/synergy-graph'

  let mode = $state<GraphMode>('ego')
  let centerOp = $state('霍尔海雅')
  let centerCov = $state<CovenantId>('preci')
  let squad = $state<string[]>([])
  let showBridges = $state(true)
  let includeDiy = $state(false)
  let hideBanned = $state(false)
  let squadShowCandidates = $state(true)
  let squadOnlyMultiBridge = $state(false)
  let tierFilter = $state<Tier | null>(null)
  let legendCollapsed = $state(false)
</script>

<script lang="ts">
  import { untrack } from 'svelte'
  import { app } from '../lib/state.svelte'
  import { skin } from '../lib/skin.svelte'
  import { asset } from '../lib/assets'
  import { opMatches } from '../lib/opsearch'
  import { covenantMenu, openMenu, operatorMenu } from '../lib/menu.svelte'
  import {
    MAX_SQUAD,
    SynergyGraphCanvas,
    analyzeSquad,
    buildGraphData,
    type GraphNode,
    type GraphOptions,
  } from '../lib/synergy-graph'
  import Icon from './Icon.svelte'
  import type { CovenantGoal, Tier as OpTier } from '../lib/api'

  const data = buildGraphData(app.catalog.operators, app.catalog.covenants)

  // 首次进入且默认干员不在当期池时回退到第一名干员
  if (!data.opByName.has(centerOp) && data.operators.length) centerOp = data.operators[0].name
  if (!data.covById.has(centerCov) && data.covenants.length) centerCov = data.covenants[0].id

  let stageEl: HTMLDivElement | undefined = $state()
  let canvasEl: HTMLCanvasElement | undefined = $state()
  let graph: SynergyGraphCanvas | undefined

  let searchQ = $state('')
  let searchOpen = $state(false)
  let optOpen = $state(false)
  let hoverTip = $state<{ node: GraphNode; x: number; y: number } | null>(null)

  const incompleteCovs = $derived(new Set(app.match.covenants.filter((c) => c.incomplete).map((c) => c.id)))
  const selectedOp = $derived(app.detail?.kind === 'operator' ? app.detail.name : null)

  const squadAnalysis = $derived(
    analyzeSquad(data, { squad, banned: app.banned, hideBanned, includeDiy }),
  )

  const hasCustomOpts = $derived(
    tierFilter !== null || !showBridges || includeDiy || hideBanned || !squadShowCandidates || squadOnlyMultiBridge,
  )

  // 响应从详情页点「在图谱中查看」跳入
  $effect(() => {
    const req = app.codexGraph
    if (!req) return
    app.codexGraph = null
    if (req.kind === 'operator' && data.opByName.has(req.name)) {
      centerOp = req.name
      mode = 'ego'
    } else if (req.kind === 'covenant' && data.covById.has(req.id)) {
      centerCov = req.id
      mode = 'covenant'
    }
  })

  const buildOpts = (): GraphOptions => ({
    mode,
    centerOp,
    centerCov,
    squad,
    selectedOp,
    showBridges,
    includeDiy,
    hideBanned,
    squadShowCandidates,
    squadOnlyMultiBridge,
    tierFilter,
    banned: app.banned,
    inferred: app.inferred,
    tracked: app.tracked,
    incompleteCovs,
  })

  function toggleSquadOp(name: string, enterSquad = true) {
    if (squad.includes(name)) {
      squad = squad.filter((x) => x !== name)
      app.showToast(`已移出编队：${name}`)
      return
    }
    if (squad.length >= MAX_SQUAD) {
      app.showToast(`编队最多 ${MAX_SQUAD} 人，请先移出一名干员`, true)
      return
    }
    squad = [...squad, name]
    if (enterSquad) mode = 'squad'
    app.showToast(`已加入编队：${name}（${squad.length}/${MAX_SQUAD}）`)
  }

  function importFromTarget() {
    const t = app.active
    if (!t?.members.length) {
      app.showToast('当前没有目标阵容可导入', true)
      return
    }
    const picked = t.members.map((m) => m.name).filter((n) => data.opByName.has(n)).slice(0, MAX_SQUAD)
    squad = picked
    mode = 'squad'
    app.showToast(`已从「${app.target?.name ?? '目标阵容'}」导入 ${picked.length} 名干员`)
  }

  function saveSquadAsLineup() {
    if (!squad.length) return
    const goals: CovenantGoal[] = squadAnalysis.covenants
      .filter((c) => c.activated)
      .slice(0, 6)
      .map((c) => {
        const level = c.cov.thresholds.length >= 2 && c.effectiveCount >= c.cov.thresholds[1] ? 2 : 1
        return { id: c.cov.id, level }
      })
    const autoName = goals.slice(0, 2).map((g) => data.covById.get(g.id)?.name).filter(Boolean).join('·') || '图谱编队'
    app.detail = null
    app.editing = {
      id: '',
      name: autoName,
      goals,
      members: squad.map((name) => ({ name })),
      equipment: [],
      strategyId: null,
      source: 'user',
      updatedAt: new Date().toISOString(),
    }
  }

  // 挂载和销毁 Canvas 引擎
  $effect(() => {
    if (!canvasEl || !stageEl) return
    const instance = new SynergyGraphCanvas(canvasEl, stageEl, data, untrack(buildOpts), {
      onHover(node, sx, sy) {
        hoverTip = node ? { node, x: sx, y: sy } : null
      },
      onClick(node) {
        if (node.type === 'op') {
          app.detail = { kind: 'operator', name: node.key }
        } else {
          app.detail = { kind: 'covenant', id: node.key }
        }
      },
      onDoubleClick(node) {
        if (node.type === 'op') {
          if (mode === 'squad') {
            toggleSquadOp(node.key, true)
          } else {
            centerOp = node.key
            mode = 'ego'
            app.detail = { kind: 'operator', name: node.key }
          }
        } else {
          centerCov = node.key
          mode = 'covenant'
        }
      },
      onContextMenu(node, e) {
        if (node.type === 'op') {
          const base = operatorMenu(node.key, () => (app.detail = { kind: 'operator', name: node.key }))
          const inSq = squad.includes(node.key)
          openMenu(e, {
            ...base,
            items: [
              {
                label: inSq ? '移出图谱编队' : `加入图谱编队（${squad.length}/${MAX_SQUAD}）`,
                icon: inSq ? 'close' : 'add',
                run: () => toggleSquadOp(node.key, true),
              },
              {
                label: '以此干员为中心聚焦',
                icon: 'focus',
                run: () => {
                  centerOp = node.key
                  mode = 'ego'
                },
              },
              'sep',
              ...base.items,
            ],
          })
        } else {
          const base = covenantMenu(node.key, () => (app.detail = { kind: 'covenant', id: node.key }))
          openMenu(e, {
            ...base,
            items: [
              {
                label: '在阵营星图中展开',
                icon: 'focus',
                run: () => {
                  centerCov = node.key
                  mode = 'covenant'
                },
              },
              'sep',
              ...base.items,
            ],
          })
        }
      },
    })
    graph = instance
    instance.rebuild(true)
    return () => {
      instance.destroy()
      graph = undefined
    }
  })

  // 布局相关状态变化时重建图
  $effect(() => {
    const opts = {
      mode,
      centerOp,
      centerCov,
      squad: [...squad],
      selectedOp: untrack(() => selectedOp),
      showBridges,
      includeDiy,
      hideBanned,
      squadShowCandidates,
      squadOnlyMultiBridge,
      tierFilter: untrack(() => tierFilter),
      banned: hideBanned ? app.banned : untrack(() => app.banned),
      inferred: untrack(() => app.inferred),
      tracked: untrack(() => app.tracked),
      incompleteCovs: untrack(() => incompleteCovs),
    }
    graph?.updateOptions(opts, true, true)
  })

  // 视觉高亮/禁用状态变化时仅重绘，不打断当前视角
  $effect(() => {
    const opts = buildOpts()
    graph?.updateOptions(opts, false, false)
  })

  // 跟随皮肤、浅深配色、自定义强调色刷新画布配色
  $effect(() => {
    skin.id
    skin.scheme
    app.settings.uiAccent
    requestAnimationFrame(() => graph?.refreshPalette())
  })

  // 快速定位搜索结果（干员 + 盟约）
  const searchResults = $derived.by(() => {
    const k = searchQ.trim().toLowerCase()
    if (!k) return { covs: [] as typeof data.covenants, ops: [] as typeof data.operators }
    const covs = data.covenants.filter((c) => c.name.toLowerCase().includes(k)).slice(0, 5)
    const ops = data.operators.filter((o) => opMatches(o.name, k)).slice(0, 10)
    return { covs, ops }
  })

  const showSquadDock = $derived(mode === 'squad' || squad.length > 0)
  const TIERS: OpTier[] = [1, 2, 3, 4, 5, 6]
</script>

<svelte:window
  onclick={(e) => {
    const el = e.target as HTMLElement | null
    if (!el?.closest('.g-pop-wrap')) optOpen = false
    if (!el?.closest('.g-search')) searchOpen = false
  }}
  onkeydown={(e) => {
    if (e.key === 'Escape') {
      optOpen = false
      searchOpen = false
    }
  }}
/>

<div class="sg">
  <!-- 窄栏里视图切换单独占一行 -->
  <div class="bar">
    <div class="modes" role="tablist" aria-label="图谱模式">
      <button
        class:on={mode === 'squad'}
        onclick={() => {
          if (!squad.length) squad = [selectedOp ?? centerOp]
          mode = 'squad'
        }}
      >
        编队网 <em class="cnt">{squad.length}/{MAX_SQUAD}</em>
      </button>
      <button class:on={mode === 'ego'} onclick={() => (mode = 'ego')}>聚焦网</button>
      <button class:on={mode === 'covenant'} onclick={() => (mode = 'covenant')}>阵营星图</button>
    </div>

    <div class="g-search">
      <Icon name="search" size={13} />
      <input
        bind:value={searchQ}
        onfocus={() => (searchOpen = true)}
        oninput={() => (searchOpen = true)}
        placeholder="定位干员 / 盟约…"
      />
      {#if searchOpen && searchQ.trim()}
        <div class="drop">
          {#each searchResults.covs as c (c.id)}
            <button
              class="drow"
              onclick={() => {
                centerCov = c.id
                mode = 'covenant'
                searchOpen = false
                searchQ = ''
              }}
            >
              <img class="bond" src={asset.bond(c.id)} alt="" />
              <b>{c.name}</b>
              <small>{c.kind === 'core' ? '核心' : '附加'} · 星图</small>
            </button>
          {/each}
          {#each searchResults.ops as o (o.name)}
            {@const inSq = squad.includes(o.name)}
            <div class="drow op">
              <button
                class="dpick"
                onclick={() => {
                  centerOp = o.name
                  mode = 'ego'
                  app.detail = { kind: 'operator', name: o.name }
                  searchOpen = false
                  searchQ = ''
                }}
              >
                <img src={asset.operator(o.name)} alt="" />
                <b>{o.name}</b>
                <small style:color="var(--tier-{o.tier})">{o.tier}本</small>
              </button>
              <button
                class="dadd"
                class:on={inSq}
                title={inSq ? '移出编队' : '加入 8 人编队'}
                onclick={() => toggleSquadOp(o.name, true)}
              >
                {inSq ? '✓' : '+'}
              </button>
            </div>
          {/each}
          {#if !searchResults.covs.length && !searchResults.ops.length}
            <p class="dnone">没有匹配的干员或盟约</p>
          {/if}
        </div>
      {/if}
    </div>

    <div class="bar-r">
      <div class="g-pop-wrap">
        <button class="chip" class:on={optOpen} onclick={() => (optOpen = !optOpen)}>
          显示选项 ▾{#if hasCustomOpts}<i class="dot"></i>{/if}
        </button>
        {#if optOpen}
          <div class="pop">
            <div class="pg">
              <span class="pl">按等阶高亮</span>
              <div class="ptiers">
                <button class:on={tierFilter === null} onclick={() => (tierFilter = null)}>全</button>
                {#each TIERS as t (t)}
                  <button
                    class:on={tierFilter === t}
                    style:--tc="var(--tier-{t})"
                    onclick={() => (tierFilter = tierFilter === t ? null : t)}
                  >
                    {t}
                  </button>
                {/each}
              </div>
            </div>
            <div class="pg">
              <span class="pl">图谱内容</span>
              <label class="swrow"><input type="checkbox" bind:checked={showBridges} /><span>二跳阵营桥</span></label>
              <label class="swrow"><input type="checkbox" bind:checked={includeDiy} /><span>含自选干员</span></label>
              <label class="swrow"><input type="checkbox" bind:checked={hideBanned} /><span>隐藏本局禁用</span></label>
            </div>
            <div class="pg">
              <span class="pl">编队协同网</span>
              <label class="swrow"><input type="checkbox" bind:checked={squadShowCandidates} /><span>显示外圈补齐候选</span></label>
              <label class="swrow"><input type="checkbox" bind:checked={squadOnlyMultiBridge} /><span>仅看多盟约黄金桥</span></label>
            </div>
          </div>
        {/if}
      </div>

      <button class="chip" title="适应画面" onclick={() => graph?.fitToView()}>适应</button>
      {#if !app.workbench}
        <button class="chip hi" title="展开宽屏工作台查看更大图谱" onclick={() => app.setWorkbench(true)}>宽屏</button>
      {/if}
    </div>
  </div>

  <!-- 8 人编队条（进入编队网或已有上阵干员时显示） -->
  {#if showSquadDock}
    <div class="dock">
      <div class="slots">
        {#each Array(MAX_SQUAD) as _, i (i)}
          {@const name = squad[i]}
          {#if name}
            {@const o = data.opByName.get(name)!}
            {@const banned = app.banned.has(name)}
            <div
              class="slot"
              class:banned
              class:sel={selectedOp === name}
              style:--tc="var(--tier-{o.tier})"
              title="{name}（{o.tier}本）{banned ? ' · 本局已禁' : ''}，点击看详情"
            >
              <button class="sav" onclick={() => (app.detail = { kind: 'operator', name })}>
                <img src={asset.operator(name)} alt={name} />
                <em>{o.tier}</em>
              </button>
              <button class="srm" title="移出编队" onclick={() => toggleSquadOp(name, false)}>×</button>
            </div>
          {:else}
            <span class="slot empty">+{i + 1}</span>
          {/if}
        {/each}
      </div>

      <div class="dock-covs">
        {#each squadAnalysis.covenants as c (c.cov.id)}
          <button
            class="scov"
            class:on={c.activated}
            class:core={c.cov.kind === 'core'}
            class:bad={c.isSoloBroken}
            onclick={() => {
              centerCov = c.cov.id
              mode = 'covenant'
            }}
          >
            <img src={asset.bond(c.cov.id)} alt="" />
            <span>{c.cov.name}</span>
            <em>
              {c.isSoloBroken
                ? `冲突`
                : c.activated
                ? `✓${c.effectiveCount}/${c.activateCount}`
                : `${c.effectiveCount}/${c.activateCount} 差${c.missing}`}
            </em>
          </button>
        {:else}
          <span class="dock-hint">搜索干员点 +，或双击图上节点即可加入最多 8 人编队</span>
        {/each}
      </div>

      <div class="dock-ops">
        {#if app.active?.members.length}
          <button class="chip sm" title="导入当前目标阵容的干员" onclick={importFromTarget}>导入目标</button>
        {/if}
        {#if squad.length}
          <button class="chip sm hi" title="把当前编队和激活盟约保存为我的阵容" onclick={saveSquadAsLineup}>存为阵容</button>
          <button class="chip sm" onclick={() => (squad = [])}>清空</button>
        {/if}
      </div>
    </div>
  {/if}

  <!-- HiDPI 交互画布 -->
  <div class="stage" bind:this={stageEl}>
    <canvas bind:this={canvasEl}></canvas>

    <!-- 顶部状态摘要 -->
    <div class="hud">
      {#if mode === 'squad'}
        <span class="hpill hi">编队 {squad.length}/{MAX_SQUAD} · 已激活 {squadAnalysis.covenants.filter((c) => c.activated).length} 盟约</span>
        <span class="hpill">双击外圈候选直接上阵</span>
      {:else if mode === 'ego'}
        {@const op = data.opByName.get(centerOp)}
        {#if op}
          <span class="hpill hi">{op.name}（{op.tier}本）</span>
          {#each [...op.core, ...op.extra] as cid (cid)}
            {@const c = data.covById.get(cid)}
            {#if c}
              <button class="hpill act" onclick={() => ((centerCov = cid), (mode = 'covenant'))}>
                <img src={asset.bond(cid)} alt="" />{c.name}
              </button>
            {/if}
          {/each}
          <button class="hpill act" onclick={() => toggleSquadOp(op.name, true)}>
            {squad.includes(op.name) ? '✓ 已在编队' : '+ 加入编队'}
          </button>
        {/if}
      {:else}
        {@const cov = data.covById.get(centerCov)}
        {#if cov}
          <span class="hpill hi"><img src={asset.bond(cov.id)} alt="" />阵营星图：{cov.name}</span>
          <button class="hpill act" onclick={() => (mode = 'ego')}>回到 {centerOp}</button>
        {/if}
      {/if}
    </div>

    <!-- 缩放按钮 -->
    <div class="zoom">
      <button title="放大" onclick={() => graph?.zoomAt(1.2)}>+</button>
      <button title="重置视角" onclick={() => graph?.fitToView()}>◎</button>
      <button title="缩小" onclick={() => graph?.zoomAt(1 / 1.2)}>−</button>
    </div>

    <!-- 可折叠图例 -->
    <div class="legend" class:collapsed={legendCollapsed}>
      <button class="ltog" onclick={() => (legendCollapsed = !legendCollapsed)}>
        图例 {legendCollapsed ? '▸' : '▾'}
      </button>
      {#if !legendCollapsed}
        <div class="lbody">
          {#each TIERS as t (t)}
            <span><i class="ring" style:border-color="var(--tier-{t})"></i>{t}阶</span>
          {/each}
          <span><i class="hex core"></i>核心</span>
          <span><i class="hex"></i>附加</span>
          <span class="lhint">单击看详情 · 双击切中心/上阵 · 右键菜单 · 滚轮缩放</span>
        </div>
      {/if}
    </div>

    <!-- 悬停悬浮卡片 -->
    {#if hoverTip}
      {@const n = hoverTip.node}
      <div
        class="tip"
        style:left="{Math.min(Math.max(8, hoverTip.x + 14), Math.max(8, (stageEl?.clientWidth ?? 400) - 250))}px"
        style:top="{Math.min(Math.max(8, hoverTip.y + 14), Math.max(8, (stageEl?.clientHeight ?? 300) - 110))}px"
      >
        {#if n.type === 'op' && n.op}
          {@const op = n.op}
          <div class="tt">
            <b style:color="var(--tier-{op.tier})">{op.tier}本</b>
            <strong>{op.name}</strong>
            {#if app.banned.has(op.name)}<em class="bad">{app.inferred.has(op.name) ? '推测禁用' : '本局已禁'}</em>{/if}
          </div>
          <div class="ts">
            {[...op.core, ...op.extra].map((id) => data.covById.get(id)?.name).filter(Boolean).join(' / ') || '无盟约'}
          </div>
          {#if op.normal[0]}<div class="td">{op.normal[0].text}</div>{/if}
        {:else if n.cov}
          <div class="tt">
            <strong>{n.cov.name}</strong>
            <small>{n.cov.kind === 'core' ? '核心盟约' : '附加盟约'} · {n.cov.thresholds.join('/')}人</small>
          </div>
          {#if n.cov.effects[0]}<div class="td">{n.cov.effects[0].text}</div>{/if}
        {/if}
      </div>
    {/if}
  </div>
</div>

<style>
  .sg {
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: min-content;
    background: var(--bg-0);
    border: 1px solid var(--line-soft);
    border-radius: var(--radius-md, 6px);
    overflow: hidden;
  }

  .bar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    background: var(--bg-1);
    border-bottom: 1px solid var(--line);
    flex-wrap: wrap;
  }

  .modes {
    display: inline-flex;
    flex: none;
    padding: 2px;
    gap: 2px;
    background: var(--bg-0);
    border: 1px solid var(--line);
    border-radius: var(--radius-sm, 4px);
  }
  .modes button {
    padding: 4px 8px;
    font-size: var(--fs-sm);
    font-weight: var(--fw-semi);
    color: var(--fg-3);
    border-radius: 3px;
    white-space: nowrap;
  }
  .modes button:hover {
    color: var(--fg-1);
  }
  .modes button.on {
    color: var(--fg-0);
    background: var(--bg-3);
    box-shadow: inset 0 0 0 1px rgb(var(--mint-rgb) / 0.45);
  }
  .modes .cnt {
    font-style: normal;
    font-family: var(--font-term);
    font-size: var(--fs-xs);
    color: var(--mint);
    margin-left: 2px;
  }

  .g-search {
    position: relative;
    flex: 1 1 130px;
    min-width: 96px;
    max-width: 220px;
    display: flex;
    align-items: center;
    gap: 5px;
    height: 27px;
    padding: 0 8px;
    background: var(--bg-0);
    border: 1px solid var(--line);
    border-radius: var(--radius-sm, 4px);
    color: var(--fg-3);
  }
  .g-search input {
    flex: 1;
    min-width: 0;
    font-size: var(--fs-sm);
    color: var(--fg-1);
    background: transparent;
  }
  .drop {
    position: absolute;
    top: calc(100% + 4px);
    left: 0;
    right: -40px;
    max-height: 280px;
    overflow-y: auto;
    padding: 4px;
    background: var(--pop-bottom);
    border: 1px solid var(--line-strong);
    border-radius: var(--radius-md, 6px);
    box-shadow: 0 12px 32px rgb(var(--shade-rgb) / 0.55);
    z-index: 40;
  }
  .drow {
    width: 100%;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 6px;
    border-radius: 4px;
    font-size: var(--fs-sm);
    color: var(--fg-1);
    text-align: left;
  }
  .drow:hover {
    background: var(--bg-3);
  }
  .drow.op {
    padding: 2px 4px;
  }
  .dpick {
    flex: 1;
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    padding: 2px;
    color: inherit;
    text-align: left;
  }
  .drow img {
    width: 22px;
    height: 22px;
    border-radius: 3px;
    object-fit: cover;
    flex: none;
  }
  .drow img.bond {
    object-fit: contain;
  }
  .drow small {
    margin-left: auto;
    font-size: var(--fs-xs);
    color: var(--fg-3);
  }
  .dadd {
    width: 22px;
    height: 22px;
    border-radius: 4px;
    border: 1px solid var(--line);
    color: var(--fg-2);
    font-weight: var(--fw-bold);
  }
  .dadd:hover,
  .dadd.on {
    border-color: var(--mint);
    color: var(--mint);
    background: var(--mint-tint);
  }
  .dnone {
    margin: 0;
    padding: 8px;
    font-size: var(--fs-sm);
    color: var(--fg-3);
    text-align: center;
  }

  .bar-r {
    margin-left: auto;
    display: flex;
    align-items: center;
    gap: 5px;
    flex: none;
  }
  .chip {
    position: relative;
    height: 27px;
    padding: 0 8px;
    border-radius: var(--radius-sm, 4px);
    border: 1px solid var(--line);
    background: var(--bg-2);
    color: var(--fg-2);
    font-size: var(--fs-sm);
    font-weight: var(--fw-semi);
    white-space: nowrap;
  }
  .chip:hover,
  .chip.on {
    color: var(--fg-0);
    border-color: var(--mint);
  }
  .chip.hi {
    color: var(--mint-ink);
    background: var(--mint);
    border-color: var(--mint);
  }
  .chip.sm {
    height: 24px;
    padding: 0 7px;
    font-size: var(--fs-xs);
  }
  .dot {
    position: absolute;
    top: -3px;
    right: -3px;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: var(--gold);
  }

  .g-pop-wrap {
    position: relative;
  }
  .pop {
    position: absolute;
    top: calc(100% + 6px);
    right: 0;
    width: 224px;
    padding: 9px 10px;
    background: var(--pop-bottom);
    border: 1px solid var(--line-strong);
    border-radius: var(--radius-md, 6px);
    box-shadow: 0 14px 36px rgb(var(--shade-rgb) / 0.55);
    display: flex;
    flex-direction: column;
    gap: 9px;
    z-index: 45;
  }
  .pg {
    display: flex;
    flex-direction: column;
    gap: 5px;
  }
  .pg + .pg {
    padding-top: 8px;
    border-top: 1px solid var(--line-soft);
  }
  .pl {
    font-size: var(--fs-xs);
    font-weight: var(--fw-bold);
    color: var(--fg-3);
  }
  .ptiers {
    display: grid;
    grid-template-columns: repeat(7, 1fr);
    gap: 3px;
  }
  .ptiers button {
    height: 22px;
    border-radius: 3px;
    border: 1px solid var(--line);
    background: var(--bg-0);
    color: var(--tc, var(--fg-2));
    font-family: var(--font-term);
    font-size: var(--fs-xs);
    font-weight: var(--fw-bold);
  }
  .ptiers button.on {
    border-color: var(--tc, var(--mint));
    background: var(--bg-3);
  }
  .swrow {
    display: flex;
    align-items: center;
    gap: 7px;
    font-size: var(--fs-sm);
    color: var(--fg-1);
    cursor: pointer;
  }
  .swrow input {
    accent-color: var(--mint);
  }

  @container (max-width: 580px) {
    .modes {
      flex-basis: 100%;
    }
    .modes button {
      flex: 1;
    }
    .g-search {
      flex-basis: 96px;
    }
    .bar-r {
      position: relative;
    }
    .g-pop-wrap {
      position: static;
    }
  }

  /* 8 人上阵编队条 */
  .dock {
    flex: none;
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 6px 8px;
    padding: 6px 8px;
    background: var(--bg-1a);
    border-bottom: 1px solid var(--line);
  }
  .slots {
    display: flex;
    align-items: center;
    gap: 4px;
    flex: none;
    max-width: 100%;
  }
  .slot {
    position: relative;
    min-width: 0;
    width: 34px;
    height: 34px;
    border-radius: 4px;
    border: 1.5px solid var(--tc, var(--line));
    background: var(--bg-0);
  }
  .slot.sel {
    box-shadow: 0 0 0 1px var(--mint);
  }
  .slot.banned {
    border-color: var(--red);
  }
  .slot.banned img {
    filter: grayscale(1) brightness(0.5);
  }
  .slot.empty {
    border-style: dashed;
    border-color: var(--line);
    display: grid;
    place-items: center;
    font-family: var(--font-term);
    font-size: var(--fs-2xs);
    color: var(--fg-4);
  }
  .sav {
    position: relative;
    width: 100%;
    height: 100%;
    padding: 0;
    overflow: hidden;
    border-radius: 3px;
  }
  .sav img {
    width: 100%;
    height: 100%;
    object-fit: cover;
    display: block;
  }
  .sav em {
    position: absolute;
    left: 1px;
    bottom: 1px;
    padding: 0 3px;
    font-style: normal;
    font-family: var(--font-term);
    font-size: 9px;
    font-weight: var(--fw-bold);
    color: var(--tc);
    background: rgb(var(--bg-0-rgb) / 0.85);
    border-radius: 2px;
    line-height: 12px;
  }
  .srm {
    position: absolute;
    top: -5px;
    right: -5px;
    width: 15px;
    height: 15px;
    border-radius: 50%;
    background: var(--bg-3);
    border: 1px solid var(--line-strong);
    color: var(--fg-2);
    font-size: 11px;
    line-height: 1;
    display: grid;
    place-items: center;
    opacity: 0;
  }
  .slot:hover .srm {
    opacity: 1;
  }
  .srm:hover {
    background: var(--red);
    color: #fff;
  }

  .dock-covs {
    flex: 1 1 200px;
    min-width: 0;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
  }
  @container (max-width: 580px) {
    .dock-covs {
      flex-basis: 100%;
      max-height: 100px;
      overflow-y: auto;
    }
  }
  .scov {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 6px 2px 4px;
    border-radius: 4px;
    border: 1px solid var(--line);
    background: var(--bg-0);
    font-size: var(--fs-xs);
    color: var(--fg-2);
  }
  .scov img {
    width: 14px;
    height: 14px;
    object-fit: contain;
  }
  .scov em {
    font-style: normal;
    font-family: var(--font-term);
  }
  .scov.on {
    border-color: rgb(var(--mint-rgb) / 0.55);
    background: var(--mint-tint);
    color: var(--mint);
    font-weight: var(--fw-semi);
  }
  .scov.on.core {
    border-color: rgb(var(--gold-rgb) / 0.6);
    background: rgb(var(--gold-rgb) / 0.14);
    color: var(--gold);
  }
  .scov.bad {
    border-color: var(--red);
    background: var(--red-tint);
    color: var(--red-fg);
  }
  .dock-hint {
    font-size: var(--fs-xs);
    color: var(--fg-3);
  }
  .dock-ops {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
    margin-left: auto;
  }

  /* 画布舞台 */
  .stage {
    position: relative;
    flex: 1;
    min-height: 240px;
    overflow: hidden;
    cursor: grab;
  }
  .stage:global(.dragging) {
    cursor: grabbing;
  }
  .stage:global(.pointer) {
    cursor: pointer;
  }
  canvas {
    position: absolute;
    inset: 0;
    display: block;
    width: 100%;
    height: 100%;
  }

  .hud {
    position: absolute;
    top: 8px;
    left: 8px;
    right: 48px;
    display: flex;
    flex-wrap: wrap;
    gap: 5px;
    pointer-events: none;
  }
  .hpill {
    pointer-events: auto;
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 3px 8px;
    border-radius: 4px;
    background: rgb(var(--bg-0-rgb) / 0.86);
    border: 1px solid var(--line);
    font-size: var(--fs-xs);
    color: var(--fg-2);
  }
  .hpill.hi {
    border-color: rgb(var(--mint-rgb) / 0.5);
    color: var(--fg-1);
    font-weight: var(--fw-semi);
  }
  .hpill.act:hover {
    border-color: var(--mint);
    color: var(--mint);
  }
  .hpill img {
    width: 14px;
    height: 14px;
    object-fit: contain;
  }

  .zoom {
    position: absolute;
    right: 8px;
    bottom: 8px;
    display: flex;
    flex-direction: column;
    gap: 3px;
  }
  .zoom button {
    width: 28px;
    height: 28px;
    border-radius: 4px;
    border: 1px solid var(--line);
    background: rgb(var(--bg-0-rgb) / 0.88);
    color: var(--fg-1);
    font-size: 14px;
    font-weight: var(--fw-bold);
  }
  .zoom button:hover {
    border-color: var(--mint);
    color: var(--mint);
  }

  .legend {
    position: absolute;
    left: 8px;
    bottom: 8px;
    max-width: calc(100% - 56px);
    background: rgb(var(--bg-0-rgb) / 0.88);
    border: 1px solid var(--line-soft);
    border-radius: 5px;
    padding: 5px 8px;
    font-size: var(--fs-xs);
    color: var(--fg-2);
  }
  .legend.collapsed {
    padding: 0;
    background: transparent;
    border: none;
  }
  .ltog {
    position: absolute;
    top: -20px;
    left: 0;
    padding: 1px 7px;
    font-size: var(--fs-2xs);
    font-weight: var(--fw-bold);
    color: var(--fg-3);
    background: rgb(var(--bg-0-rgb) / 0.9);
    border: 1px solid var(--line-soft);
    border-bottom: none;
    border-radius: 4px 4px 0 0;
  }
  .legend.collapsed .ltog {
    position: static;
    border-bottom: 1px solid var(--line-soft);
    border-radius: 4px;
  }
  .lbody {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 7px;
  }
  .lbody > span {
    display: inline-flex;
    align-items: center;
    gap: 3px;
  }
  .ring {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    border: 2px solid;
  }
  .hex {
    width: 9px;
    height: 9px;
    background: var(--mint);
    clip-path: polygon(50% 0%, 100% 25%, 100% 75%, 50% 100%, 0% 75%, 0% 25%);
  }
  .hex.core {
    background: var(--gold);
  }
  .lhint {
    color: var(--fg-3);
  }

  .tip {
    position: absolute;
    pointer-events: none;
    max-width: 245px;
    padding: 7px 9px;
    border-radius: 5px;
    background: var(--pop-bottom);
    border: 1px solid rgb(var(--mint-rgb) / 0.55);
    box-shadow: 0 10px 28px rgb(var(--shade-rgb) / 0.55);
    font-size: var(--fs-xs);
    color: var(--fg-1);
    z-index: 30;
  }
  .tt {
    display: flex;
    align-items: center;
    gap: 5px;
    margin-bottom: 3px;
  }
  .tt em.bad {
    font-style: normal;
    color: var(--red-fg);
  }
  .tt small {
    color: var(--fg-3);
  }
  .ts {
    color: var(--fg-3);
    margin-bottom: 3px;
  }
  .td {
    line-height: 1.45;
    color: var(--fg-2);
    border-top: 1px dashed var(--line-soft);
    padding-top: 4px;
  }
</style>
