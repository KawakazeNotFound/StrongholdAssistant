<script lang="ts">
  import { fly, fade } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import { app } from '../lib/state.svelte'
  import { field } from '../lib/field.svelte'
  import { control } from '../lib/control.svelte'
  import type { ShopBuyIntent, ShopPlacementPhase } from '../lib/api'
  import Icon from './Icon.svelte'

  const COLLAPSED_LS = 'sa_advice.collapsed'
  let collapsed = $state((() => {
    try {
      return localStorage.getItem(COLLAPSED_LS) === 'true'
    } catch {
      return false
    }
  })())
  $effect(() => {
    try {
      localStorage.setItem(COLLAPSED_LS, String(collapsed))
    } catch {}
  })
  const controlBarVisible = $derived(!!control.job && control.dismissed !== control.job.id)

  // 商店建议（设置「商店建议」打开才有）：支持 garrison-sp3（单人规程）与 AlphaArk（全模式）。
  const a = $derived(app.settings.shopAdvice ? app.shopAdvice : null)
  const name = (targetId: string | null) =>
    targetId
      ? (app.catalog.operators.find((o) => o.charId === targetId)?.name ??
        app.catalog.equipment.find((e) => e.itemId === targetId || e.itemAliases?.includes(targetId))?.name)
      : undefined

  const ENGINE_BADGES: Record<string, string> = {
    alphaark_alldiy: 'AlphaArk · 全自选',
    alphaark_bloodwolf: 'AlphaArk · 血狼',
    alphaark: 'AlphaArk · 原版',
  }
  const engineBadge = $derived(a ? (ENGINE_BADGES[a.modelId] ?? null) : null)
  const tooltip = $derived(
    engineBadge
      ? `商店建议来自 ${engineBadge} 推理引擎，支持单人与联机全模式，仅供参考`
      : '商店建议来自 garrison-rl（作者 CarlosDJY）的模型，只按单人规程训练过，仅供参考',
  )

  // 宿主给的暂停原因（英文代号）按先后挑第一个能说清的；其余是「用了默认值」，不打扰玩家
  const REASONS: [string, string][] = [
    ['alphaArkUnavailable', 'AlphaArk 引擎不可用，请在设置里检查模型目录'],
    ['alphaArkError', 'AlphaArk 推理失败，请查看日志或重新切换引擎'],
    ['model', '商店建议模型文件缺失或未就绪'],
    ['shopClosed', '展开游戏右下角商店后，将自动给出本步决策'],
    ['shopWaiting', '正在等待商店画面稳定…'],
    ['fieldSyncing', '正在同步场上变化…'],
    ['mode', '只在单人规程里给建议'],
    ['targetCovenant', '先在「阵容」页追踪一套阵容，用它的核心盟约当本局目标'],
    ['shopPrice', '模型报价与商店实价无法核对，已暂停购买'],
    ['unitIdentity', '场上或备战区有人没认出来，先点「场上」的「识别」'],
    ['units', '场上或备战区有人没认出来，先点「场上」的「识别」'],
    ['shopCard', '商店的卡还没认全'],
    ['shopSlots', '商店的卡还没认全'],
    ['shopLayout', '商店的格子位置还没对上'],
    ['economy', '回合、资金或商店等级没读到'],
    ['hp', '血量没读到'],
    ['refreshCost', '刷新费没读到'],
    ['upgradeCost', '升级费没读到'],
    ['gameDataVersion', '游戏版本和模型对不上'],
    ['onlyEndRound', '这一轮没什么可买的了'],
    ['unsupportedTopAction', '这一轮模型更想卖人或直接结束，先不给建议'],
  ]
  const UNITS_ALPHAARK_MSG = '正在自动识别场上与备战区，或点下方「场上」的「识别」（Alt+F）'
  const reason = $derived.by(() => {
    if (a?.status !== 'unavailable') return null
    const hit = REASONS.find(([k]) => !(engineBadge !== null && k === 'mode') && a.missingInputs.includes(k))
    if (!hit) return null
    if (engineBadge !== null && (hit[0] === 'units' || hit[0] === 'unitIdentity')) return UNITS_ALPHAARK_MSG
    return hit[1]
  })
  const act = $derived(a?.status === 'ready' ? a.action : null)
  const label = $derived.by(() => {
    if (!act) return ''
    if (act.label) return act.label
    const targetName = name(act.targetId) ?? act.targetId
    if (act.kind === 'refresh') return '刷新商店'
    if (act.kind === 'upgrade') return '升级调度中心'
    if (act.kind === 'freeze') return '冻结商店'
    if (act.kind === 'sell') return `卖出${targetName ? ' ' + targetName : '干员'}`
    if (act.kind === 'field') return `上场${targetName ? ' ' + targetName : '干员'}`
    if (act.kind === 'bench') return `下场${targetName ? ' ' + targetName : '干员'}`
    if (act.kind === 'equip') return `装备道具${targetName ? ' ' + targetName : ''}`
    if (act.kind === 'link') return `建立连携${targetName ? ' ' + targetName : ''}`
    if (act.kind === 'offer') {
      return act.shopSlot !== null
        ? `免费选第 ${act.shopSlot + 1} 格${targetName ? ' ' + targetName : ''}`
        : `免费选择${targetName ? ' ' + targetName : '奖励'}`
    }
    if (act.kind === 'end') return '结束回合'
    if (act.kind === 'buy') {
      return `买第 ${(act.shopSlot ?? 0) + 1} 格${targetName ? ' ' + targetName : ''}`
    }
    return act.kind
  })
  const INTENT_TONE: Record<ShopBuyIntent, 'mint' | 'gold' | 'warm'> = {
    field: 'mint',
    mergeField: 'mint',
    merge: 'mint',
    hold: 'gold',
    equip: 'gold',
    sell: 'warm',
  }
  const PLACEMENT_PHASE_LABEL: Record<ShopPlacementPhase, string | null> = {
    midshop: '中途调整 · 暂不精摆',
    final: '终局精摆 · 摆完开战',
    preview: null,
  }
  const intentDetail = $derived(act?.intentDetail?.trim() || null)
  const intentTone = $derived(act?.intent ? (INTENT_TONE[act.intent] ?? 'neutral') : 'neutral')
  const placementPhase = $derived(a?.status === 'ready' ? (a.placementPhase ?? null) : null)
  const placementPhaseLabel = $derived(placementPhase ? (PLACEMENT_PHASE_LABEL[placementPhase] ?? null) : null)
  const valueText = $derived.by(() => {
    if (!engineBadge || !a || a.status !== 'ready') return null
    if (typeof a.value !== 'number' || !Number.isFinite(a.value)) return null
    const rounded = Math.abs(a.value) < 0.005 ? 0 : a.value
    const sign = rounded >= 0 ? '+' : ''
    return `估值 ${sign}${rounded.toFixed(2)}`
  })
  const planSteps = $derived(a?.status === 'ready' && a.planSteps && a.planSteps.length > 0 ? a.planSteps : [])
  const share = $derived(a?.preference ? Math.round(a.preference.topShare * 100) : null)
  const alts = $derived(a?.status === 'ready' && a.candidates && a.candidates.length > 1 ? a.candidates.slice(1, 3) : [])
  const ADAPT_FAMILY: Record<string, string> = { bounty: '悬赏决策', supply: '道具补给', shop: '机密商店', tactic: '战术决策' }
  const hasHardError = $derived(
    a?.status === 'unavailable' &&
      (a.missingInputs.includes('alphaArkUnavailable') ||
        a.missingInputs.includes('alphaArkError') ||
        a.missingInputs.includes('model')),
  )
  const adaptTop = $derived.by(() => {
    if (!app.settings.shopAdvice) return null
    const ad = app.match.adaptAdvice
    if (!ad || ad.status !== 'ok' || !ad.engine || !(ad.engine in ENGINE_BADGES)) return null
    const best = ad.cards.find((c) => c.rank === 1)
    if (!best) return null
    const pos = ad.cards.length === 3 ? ['左', '中', '右'][best.index] : String(best.index + 1)
    return {
      family: ad.family ? (ADAPT_FAMILY[ad.family] ?? ad.family) : '选项决策',
      pos,
      name: best.name ?? best.id ?? '选项',
      share: best.share != null ? Math.round(best.share * 100) : null,
      badge: ENGINE_BADGES[ad.engine],
    }
  })
  const showAdapt = $derived(Boolean(adaptTop && !act && !hasHardError))
  const showAdvice = $derived(!controlBarVisible && (showAdapt || Boolean(a && (act || reason))))
</script>

{#snippet toggleBtn()}
  <button
    type="button"
    class="toggle"
    aria-expanded={!collapsed}
    aria-label={collapsed ? '展开商店建议' : '收起商店建议'}
    title={collapsed ? '展开商店建议' : '收起商店建议'}
    onclick={() => (collapsed = !collapsed)}
  >
    <Icon name={collapsed ? 'arrowUp' : 'arrowDown'} size={13} />
  </button>
{/snippet}

{#if showAdvice}
  <div
    class="advice"
    class:off={!showAdapt && !act}
    class:collapsed
    title={showAdapt && adaptTop ? `选项推荐来自 ${adaptTop.badge} 推理引擎，仅供参考` : tooltip}
    in:fly={{ y: 12, duration: 180, easing: cubicOut }}
    out:fade={{ duration: 120 }}
  >
    <div class="main">
      {#if showAdapt && adaptTop}
        <Icon name="magic" size={13} />
        {#if !collapsed}<span class="k">{adaptTop.family}</span>{/if}
        <b>{adaptTop.pos} · {adaptTop.name}</b>
        {#if !collapsed}<span class="tag">{adaptTop.badge}</span>{/if}
        <span class="tail">
          {#if adaptTop.share !== null}<span class="p">推荐度 {adaptTop.share}%</span>{/if}
          {@render toggleBtn()}
        </span>
      {:else if act}
        <Icon name="magic" size={13} />
        {#if !collapsed}<span class="k">建议</span>{/if}
        <b>{label}</b>
        {#if !collapsed}
          {#if intentDetail}<span class="intent {intentTone}">{intentDetail}</span>{/if}
          {#if placementPhaseLabel}<span class="phase" class:final={placementPhase === 'final'}>{placementPhaseLabel}</span>{/if}
          {#if engineBadge && field.plan?.goal === 'alphaark' && !field.planStale && (a?.placementPhase === 'midshop' || a?.placementPhase === 'final')}<span class="board-hint">站位已标在下方棋盘</span>{/if}
          {#if engineBadge}<span class="tag">{engineBadge}</span>{/if}
        {/if}
        <span class="tail">
          {#if !collapsed && valueText !== null}<span class="v" title="AlphaArk 价值网络局势估分（仅供参考，数值越高局势越优）">{valueText}</span>{/if}
          {#if share !== null}<span class="p">把握 {share}%</span>{/if}
          <button
            type="button"
            class="sync-btn"
            class:busy={field.recognizing}
            disabled={field.recognizing}
            title="重新识别当前场上并刷新模型建议"
            onclick={() => field.recognize()}
          ><Icon name="scan" size={11} />{field.recognizing ? '同步中' : '刷新'}</button>
          <button
            type="button"
            class="place-mode"
            class:on={control.autoPlacement}
            title={control.autoPlacement ? '当前：全自动模式（自动买卖/装备/摆位/准备/选牌，点击切回人工）' : '当前：人工模式（点击切到全自动模式）'}
            onclick={() => control.setAutoPlacement(!control.autoPlacement)}
          >{control.autoPlacement ? '全自动' : '人工'}</button>
          {@render toggleBtn()}
        </span>
      {:else}
        <Icon name="warn" size={13} />
        <span class="r">商店建议：{reason}</span>
        <span class="tail">
          {#if !collapsed && engineBadge}<span class="tag">{engineBadge}</span>{/if}
          <button
            type="button"
            class="sync-btn"
            class:busy={field.recognizing}
            disabled={field.recognizing}
            title="重新识别当前场上并刷新模型建议"
            onclick={() => field.recognize()}
          ><Icon name="scan" size={11} />{field.recognizing ? '同步中' : '刷新'}</button>
          {@render toggleBtn()}
        </span>
      {/if}
    </div>
    {#if !showAdapt && !collapsed && planSteps.length > 0}
      <div class="plan-steps">
        <span class="plan-k">后续：</span>{planSteps.map((s) => s.label).join(' → ')}
      </div>
    {/if}
    {#if !showAdapt && !collapsed && alts.length > 0}
      <div class="alts">
        {#each alts as c, i (`${i}:${c.kind}:${c.label}`)}
          <span class="alt">{c.label} {Math.round(c.share * 100)}%</span>
        {/each}
      </div>
    {/if}
  </div>
{/if}

<style>
  .advice {
    position: absolute;
    left: 8px;
    right: 8px;
    bottom: 8px;
    /* 高于 main 层叠上下文，低于所有抽屉/弹窗（SettingsSheet 10+、DetailSheet 30+）和 ControlBar（40） */
    z-index: 8;
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 8px 10px;
    border-radius: 4px;
    background:
      var(--noise),
      linear-gradient(180deg, var(--pop-top), var(--pop-bottom));
    box-shadow:
      inset 0 0 0 1px var(--line-strong),
      inset 0 2px 0 var(--mint),
      0 8px 24px rgb(var(--shade-rgb) / 0.55);
    color: var(--fg-1);
    font-size: 12px;
    line-height: 1.4;
    transition: right var(--t-mid) var(--ease-out);
  }
  .advice.collapsed {
    padding: 5px 10px;
  }
  .main {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 3px 6px;
    min-width: 0;
  }
  .advice.collapsed .main {
    flex-wrap: nowrap;
    overflow: hidden;
  }
  .advice :global(svg) {
    flex: none;
    color: var(--mint);
  }
  .advice.off {
    box-shadow:
      inset 0 0 0 1px var(--line-strong),
      inset 0 2px 0 var(--line-strong),
      0 8px 24px rgb(var(--shade-rgb) / 0.45);
    color: var(--fg-3);
  }
  .advice.off :global(svg) {
    color: var(--fg-3);
  }
  .k {
    flex: none;
    color: var(--fg-3);
  }
  b {
    color: var(--mint);
    font-weight: 600;
    min-width: 0;
    word-break: break-word;
  }
  .advice.collapsed b,
  .advice.collapsed .r {
    flex: 0 1 auto;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .tag {
    flex: none;
    padding: 0 5px;
    border-radius: 3px;
    background: var(--bg-2);
    color: var(--fg-3);
    font-size: 10px;
    line-height: 1.5;
  }
  .board-hint {
    flex: none;
    padding: 0 5px;
    border: 1px solid color-mix(in srgb, var(--mint) 60%, transparent);
    border-radius: 3px;
    color: var(--mint);
    background: color-mix(in srgb, var(--mint) 12%, transparent);
    font-size: 10px;
    line-height: 1.5;
  }
  .intent {
    flex: none;
    padding: 0 5px;
    border: 1px solid var(--line);
    border-radius: 3px;
    font-size: 10px;
    line-height: 1.5;
  }
  .intent.mint {
    color: var(--mint);
    border-color: rgb(var(--mint-rgb) / 0.5);
    background: rgb(var(--mint-rgb) / 0.12);
  }
  .intent.gold {
    color: var(--gold);
    border-color: rgb(var(--gold-rgb) / 0.45);
    background: rgb(var(--gold-rgb) / 0.1);
  }
  .intent.warm {
    color: var(--red-fg);
    border-color: rgb(var(--red-rgb) / 0.4);
    background: rgb(var(--red-rgb) / 0.1);
  }
  .intent.neutral {
    color: var(--fg-2);
    border-color: var(--line);
    background: var(--bg-2);
  }
  .phase {
    flex: none;
    padding: 0 5px;
    border: 1px solid var(--line);
    border-radius: 3px;
    background: var(--bg-2);
    color: var(--fg-2);
    font-size: 10px;
    line-height: 1.5;
  }
  .phase.final {
    color: var(--gold);
    border-color: rgb(var(--gold-rgb) / 0.45);
    background: rgb(var(--gold-rgb) / 0.1);
  }
  .tail {
    flex: none;
    margin-left: auto;
    display: inline-flex;
    align-items: center;
    gap: 6px;
    font-variant-numeric: tabular-nums;
  }
  .toggle {
    flex: none;
    display: inline-grid;
    place-items: center;
    width: 20px;
    height: 20px;
    padding: 0;
    border-radius: 3px;
    color: var(--fg-3);
  }
  .toggle:hover {
    color: var(--fg-1);
    background: var(--bg-3);
  }
  .toggle :global(svg) {
    color: currentColor;
  }
  .sync-btn {
    flex: none;
    display: inline-flex;
    align-items: center;
    gap: 3px;
    height: 19px;
    padding: 0 6px;
    border-radius: 3px;
    font-size: 10px;
    font-weight: 500;
    color: var(--fg-2);
    background: var(--bg-2);
    box-shadow: inset 0 0 0 1px var(--line);
  }
  .sync-btn:hover:not(:disabled) {
    color: var(--fg-0);
    background: var(--bg-3);
  }
  .sync-btn:disabled,
  .sync-btn.busy {
    opacity: 0.65;
    cursor: default;
  }
  .sync-btn :global(svg) {
    color: currentColor;
  }
  .place-mode {
    flex: none;
    height: 19px;
    padding: 0 6px;
    border-radius: 3px;
    font-size: 10px;
    font-weight: 600;
    color: var(--fg-2);
    background: var(--bg-2);
    box-shadow: inset 0 0 0 1px var(--line);
  }
  .place-mode:hover {
    color: var(--fg-0);
    background: var(--bg-3);
  }
  .place-mode.on {
    color: var(--mint-ink);
    background: var(--mint);
    box-shadow: none;
  }
  .v {
    color: var(--fg-2);
  }
  .p {
    color: var(--fg-3);
  }
  .r {
    min-width: 0;
  }
  .plan-steps {
    padding-left: 19px;
    color: var(--fg-2);
    font-size: 11px;
    line-height: 1.45;
    overflow-wrap: anywhere;
    word-break: break-word;
  }
  .plan-k {
    color: var(--fg-3);
  }
  .alts {
    display: flex;
    flex-wrap: wrap;
    gap: 6px 10px;
    padding-left: 19px;
    color: var(--fg-3);
    font-size: 11px;
    font-variant-numeric: tabular-nums;
  }
  .alt {
    white-space: nowrap;
  }
</style>
