<script lang="ts">
  import { sheet } from '../lib/sheet'
  import { fade } from 'svelte/transition'
  import { app, type Detail } from '../lib/state.svelte'
  import { covenantMenu, openMenu, operatorMenu } from '../lib/menu.svelte'
  import { asset, ROMAN, fmtHp } from '../lib/assets'
  import BondIcon from './BondIcon.svelte'
  import TierBadge from './TierBadge.svelte'
  import OpTile from './OpTile.svelte'
  import GameText from './GameText.svelte'
  import BossRoutes from './BossRoutes.svelte'
  import Icon from './Icon.svelte'
  import TipsBlock from './TipsBlock.svelte'
  import { effective, defaultsFor, setMyDefault } from '../lib/opconfig'
  import { api, type Enemy, type Operator } from '../lib/api'
  import { roster, diyPool } from '../lib/roster.svelte'
  import SearchForecast from './SearchForecast.svelte'
  import { ROLES } from '../lib/roles'
  import { ratings } from '../lib/ratings.svelte'

  // 底部详情面板：点击打开，固定不随鼠标消失。面板里再点开的详情叠在上面（SA-14）：
  // ×、Esc、鼠标后退键只关最上面一层，回到下面那层；点遮罩整叠关掉
  const d = $derived(app.detail)
  const depth = $derived(app.detailStack.length)
  const closeAll = () => (app.detail = null)
  const close = () => app.popDetail()
  const title = (x: Detail) =>
    x.kind === 'covenant' ? app.cov(x.id).name
    : x.kind === 'boss' ? app.catalog.bosses.find((b) => b.id === x.id)!.name
    : x.kind === 'enemy' ? enemyById(x.id).name
    : x.name
  const below = $derived(depth > 1 ? title(app.detailStack[depth - 2]) : null)
  // 社区评分（SA-7）：打开干员、装备详情时才去广场取，满 5 人才有均分
  $effect(() => {
    if (d?.kind === 'operator' || d?.kind === 'equipment') ratings.load()
  })
  const SEARCH_ITEMS = ['寻呼模块', '简易通讯机']
  function sideBack(e: MouseEvent) {
    if (!d || e.button !== 3) return
    e.preventDefault()
    close()
  }
  const showEq = (name: string) => app.pushDetail({ kind: 'equipment', name })
  const showOp = (name: string) => app.pushDetail({ kind: 'operator', name })
  const showCov = (id: string) => app.pushDetail({ kind: 'covenant', id })
  const openGraph = (target: { kind: 'operator'; name: string } | { kind: 'covenant'; id: string }) => {
    app.codexGraph = target
    app.setTab('codex')
    if (!app.workbench) closeAll()
  }
  const showOpMenu = (event: MouseEvent, name: string) => openMenu(event, operatorMenu(name, () => showOp(name)))
  const showCovMenu = (event: MouseEvent, id: string) => openMenu(event, covenantMenu(id, () => showCov(id)))
  // 我的默认（v0.7.0）：加干员进阵容时按这个预填，已存的阵容不变
  const my = $derived(app.settings.operatorDefaults)
  function setDef(o: Operator, patch: { skill?: string; module?: string } | null) {
    app.settings.operatorDefaults = setMyDefault(my, o, patch)
    app.saveSettings()
  }
  // 敌人资料（v0.9.5）：特训敌人变体和首领；更细的去 PRTS 看（页面名就是敌人名）
  const enemyById = (id: string) => app.catalog.enemies.find((e) => e.id === id)!
  const openPrts = (name: string) => api.openUrl(`https://prts.wiki/w/${encodeURIComponent(name)}`)
  // 敌人实际属性（v1.0.0）：本局模式 + 回合的累计加成；回合默认当前回合，可以往前后翻着看；没模式或没数据只显示基础属性
  const buffMode = $derived(app.match.mode && app.catalog.enemyBuffs?.[app.match.mode.id] ? app.match.mode : null)
  const buffTable = $derived(buffMode ? app.catalog.enemyBuffs[buffMode.id] : null)
  let pickRound = $state<number | null>(null)
  $effect(() => {
    d?.kind === 'enemy' && d.id
    pickRound = null
  })
  const statRound = $derived(buffTable ? Math.min(Math.max(pickRound ?? app.match.economy?.round ?? 1, 1), 20) : null)
  function enemyStats(en: Enemy) {
    const row = buffTable && statRound ? buffTable[Math.min(statRound, buffTable.length) - 1] : null
    const b = row ? (row.overrides?.[en.id] ?? row) : null
    const t = b ? en.attackTime / ((100 + b.attackSpeed) / 100) : en.attackTime
    return [
      ['生命', b ? Math.round(en.hp * b.hp) : en.hp, en.hp],
      ['攻击', b ? Math.round(en.atk * b.atk) : en.atk, en.atk],
      ['防御', en.def, en.def],
      ['法抗', en.res, en.res],
      ['攻击间隔', `${+t.toFixed(2)} 秒`, `${en.attackTime} 秒`],
      ['移速', b ? +(en.speed * b.speed).toFixed(2) : en.speed, en.speed],
      ['重量', en.weight, en.weight],
    ] as const
  }
</script>

<svelte:window onkeydown={(e) => d && e.key === 'Escape' && close()} onmouseup={sideBack} />

<!-- 社区评分一行：满 5 人显示均分，不到 5 人写人数，没有就只给去评分的入口 -->
{#snippet rating(kind: 'operator' | 'equipment', name: string)}
  {@const r = ratings.get(kind, name)}
  <button class="rate" title="在阵容广场查看短评或评分" onclick={() => api.openUrl(ratings.url(kind, name))}>
    {#if r?.avg != null}<Icon name="starFill" size={12} /><b>{r.avg.toFixed(1)}</b><span>{r.count} 人评分</span>
    {:else if r?.count}<Icon name="star" size={12} /><span>{r.count} 人评分，满 5 人显示均分</span>
    {:else}<Icon name="star" size={12} /><span>暂无评分</span>{/if}
    <em>去评分</em>
  </button>
{/snippet}

{#if d}
  <div class="scrim dock" transition:fade={{ duration: 160 }} onclick={closeAll} role="presentation"></div>
  <!-- 叠了几层：顶上露出一两道窄边，像压着的卡片 -->
  <aside class="sheet win" class:l2={depth === 2} class:l3={depth > 2} transition:sheet={{ y: 320, duration: 240 }}>
    <!-- 详情的标题块：拖动条、关闭和头像、名字一起固定在上面，下面的说明自己滚；可露希尔下顶上是窗口标题栏 -->
    <header class="bar">
      <span class="grip"></span>
      <button class="x" onclick={close} aria-label={below ? `关闭，回到${below}` : '关闭'} title={below ? `关闭，回到${below}` : undefined}>
        <Icon name="close" size={16} />
      </button>
    {#if d.kind === 'operator'}
      {@const o = app.op(d.name)}
      {@const banned = app.banned.has(o.name)}
      {@const tm = app.active?.members.find((m) => m.name === o.name)}
      {@const inTarget = !!tm}
      {@const ef = tm ? effective(tm, o, app.settings.operatorDefaults) : null}
      <div class="hero">
        <span class="pic" style:--c="var(--tier-{o.tier})"><img src={asset.operator(o.name)} alt="" /></span>
        <div class="meta">
          <div class="nm"><TierBadge tier={o.tier} size={20} /><h3>{o.name}</h3>{#if o.price !== undefined}<span class="price" title="商店购买价" style:--coin="url({asset.hud('s_icon_gold')})"><i></i>{o.price}</span>{/if}</div>
          <div class="bonds">
            {#each o.core as c (c)}
              <BondIcon id={c} size={18} badge on onclick={() => showCov(c)} oncontext={(event) => showCovMenu(event, c)} />
            {/each}
            {#each o.extra as c (c)}
              <BondIcon id={c} size={18} badge onclick={() => showCov(c)} oncontext={(event) => showCovMenu(event, c)} />
            {/each}
            {#each o.roles ?? [] as r (r)}
              {@const role = ROLES.find((x) => x.id === r)!}
              <span class="role" title={role.tip}>{role.label}</span>
            {/each}
          </div>
          {@render rating('operator', o.name)}
          {#if o.obtain}<span class="obtain">不可招募 · {o.obtain}</span>{/if}
          {#if o.diy}<span class="obtain">自选干员 · 开局选好后会在商店刷出</span>{/if}
          {#if banned}<span class="warn">本局已被禁用</span>{/if}
          <!-- 目标阵容里这名干员的配置（v0.7.0） -->
          {#if tm && ef}
            <span class="cfgl">本阵容：{[tm.elite && '精锐', o.skills?.find((k) => k.id === ef.skill)?.name, o.modules?.length ? (o.modules.find((k) => k.id === ef.module)?.name ?? '不带模组') : ''].filter(Boolean).join(' · ')}</span>
          {/if}
        </div>
      </div>
    {:else if d.kind === 'equipment'}
      {@const e = app.eq(d.name)}
      {@const inTarget = !!app.active?.equipment.includes(e.name)}
      {@const trk = app.trackedEq.has(e.name)}
      <div class="hero">
        <span class="pic eqp" style:--c="var(--tier-{e.tier})"><img src={asset.equipment(e.name)} alt="" /></span>
        <div class="meta">
          <div class="nm"><TierBadge tier={e.tier} size={20} /><h3>{e.name}</h3>{#if e.price}<span class="price" title="商店购买价：普通{e.price.elite !== undefined ? ' / 精锐' : ''}" style:--coin="url({asset.hud('s_icon_gold')})"><i></i>{e.price.normal}{#if e.price.elite !== undefined}<small>/ {e.price.elite}</small>{/if}</span>{/if}</div>
          <div class="sub">{e.categories.join(' · ')}</div>
          {@render rating('equipment', e.name)}
        </div>
      </div>
    {:else if d.kind === 'covenant'}
      {@const c = app.cov(d.id)}
      {@const mc = app.matchCovenant(c.id)}
      {@const members = app.catalog.operators.filter((o) => o.core.includes(c.id) || o.extra.includes(c.id)).sort((a, b) => a.tier - b.tier)}
      <div class="hero">
        <BondIcon id={c.id} size={56} on={!mc?.incomplete} incomplete={mc?.incomplete} oncontext={(event) => showCovMenu(event, c.id)} />
        <div class="meta">
          <div class="nm"><h3>{c.name}</h3><span class="kind">{c.kind === 'core' ? '核心盟约' : '附加盟约'}</span></div>
          <div class="sub">激活：{c.thresholds.map((t) => `${t} 人`).join(' / ')}</div>
          {#if mc?.incomplete}<span class="warn">本局有所含干员被禁用</span>{/if}
          <button class="favbtn" class:fav={app.focusCovs.has(c.id)} onclick={() => app.toggleFocusCov(c.id)}>
            <Icon name={app.focusCovs.has(c.id) ? 'heartFill' : 'heart'} size={13} />{app.focusCovs.has(c.id) ? '已特别关注' : '特别关注'}
          </button>
          <button class="favbtn" onclick={() => openGraph({ kind: 'covenant', id: c.id })}>
            <Icon name="focus" size={13} />在图谱中查看
          </button>
        </div>
      </div>
    {:else if d.kind === 'boss'}
      {@const b = app.catalog.bosses.find((x) => x.id === d.id)!}
      <div class="hero">
        <span class="pic" style:--c="var(--gold)"><img src={asset.boss(b.id)} alt="" /></span>
        <div class="meta">
          <span class="leader">敌方领袖</span>
          <h3>{b.name}</h3>
          {#if b.hidingCore}<span class="obtain">有隐秘核心</span>{/if}
          <button class="favbtn" onclick={() => openPrts(b.name)}>在 PRTS 查看<Icon name="arrowRight" size={12} /></button>
        </div>
      </div>
    {:else if d.kind === 'enemy'}
      {@const en = enemyById(d.id)}
      <div class="hero">
        <span class="pic enp" style:--c={en.level === 'BOSS' ? 'var(--gold)' : en.level === 'ELITE' ? 'var(--red)' : 'var(--fg-4)'}><img src={asset.enemy(en.id)} alt="" /></span>
        <div class="meta">
          <span class="lvtag" class:boss={en.level === 'BOSS'} class:elite={en.level === 'ELITE'}>{en.level === 'BOSS' ? '领袖' : en.level === 'ELITE' ? '精英' : '普通'}</span>
          <h3>{en.name}</h3>
          <span class="etags">
            <em>{en.motion === 'FLY' ? '空中' : '地面'}</em>
            {#if en.attackType}<em>{en.attackType}</em>{/if}
            {#each en.damage as dm (dm)}<em class:mag={dm === '法术'}>{dm}</em>{/each}
          </span>
          <button class="favbtn" onclick={() => openPrts(en.name)}>在 PRTS 查看<Icon name="arrowRight" size={12} /></button>
        </div>
      </div>
    {/if}
    </header>
    <div class="scroll">
    {#if d.kind === 'operator'}
      {@const o = app.op(d.name)}
      {@const banned = app.banned.has(o.name)}
      {@const tm = app.active?.members.find((m) => m.name === o.name)}
      {@const inTarget = !!tm}
      {@const ef = tm ? effective(tm, o, app.settings.operatorDefaults) : null}
      {@const rr = roster.byName.get(o.name)}
      <!-- 普通和精锐并排一屏看，精锐里变化的数字高亮 -->
      <div class="body">
        {#each o.normal as t, i (i)}
          {@const e = o.elite[i]}
          <div class="trait col">
            <span class="tt">{t.type}</span>
            {#if e.text === t.text}
              <div class="lv"><span class="lt">普通 / 精锐</span><GameText text={t.text} /></div>
            {:else}
              <div class="lv"><span class="lt">普通</span><GameText text={t.text} /></div>
              <div class="lv"><span class="lt el">精锐</span><GameText text={e.text} compare={t.text} /></div>
            {/if}
          </div>
        {/each}
        <!-- 天赋（SA-35）：精锐不同时并排对比 -->
        {#if o.talents}
          <div class="trait col">
            <span class="tt">天赋</span>
            {#if o.talents.elite}
              <div class="lv"><span class="lt">普通</span><span class="tl">{#each o.talents.normal as t, i (i)}<GameText text={t} />{/each}</span></div>
              <div class="lv"><span class="lt el">精锐</span><span class="tl">{#each o.talents.elite as t, i (i)}<GameText text={t} compare={o.talents.normal[i]} />{/each}</span></div>
            {:else}
              <div class="lv"><span class="lt">普通 / 精锐</span><span class="tl">{#each o.talents.normal as t, i (i)}<GameText text={t} />{/each}</span></div>
            {/if}
          </div>
        {/if}
        <!-- 我的干员（任务 163）：读过物资调配页的干员，这里显示读到的皮肤、技能、模组、潜能，能手动改；
             技能、模组就是我的默认（读到时一起设好），改了两边一起改。没读过的只显示我的默认 -->
        {#if rr || o.skills?.length > 1 || o.modules?.length}
          {@const dd = defaultsFor(o, my)}
          {@const changed = !!my[o.name]}
          {@const pick = (k: 'skill' | 'module', v: string) => (rr ? roster.edit(o, { [k]: v }) : setDef(o, { [k]: v }))}
          <div class="mydef" class:mine={!!rr}>
            <div class="mdh">
              <span class="tt">{rr ? '我的干员' : '我的默认'}</span>
              {#if rr?.edited?.length}<em class="chg">手动改过</em>
              {:else if !rr && changed}<em class="chg">已改</em><button class="link" onclick={() => setDef(o, null)}>恢复</button>{/if}
              <span class="hint">{rr ? '游戏里读到' : '加进阵容时按这个预填'}</span>
            </div>
            {#if rr && o.skins?.length}
              <div class="mdo">
                <span class="cl">皮肤</span>
                {#each o.skins as k (k.id)}
                  <button class="opt skin" class:on={rr.skin === k.id} title={k.name} onclick={() => roster.edit(o, { skin: k.id })}>
                    <img src={asset.avatar(k.id)} alt={k.name} onerror={(e) => { const im = e.currentTarget as HTMLImageElement; if (!im.dataset.fb) { im.dataset.fb = '1'; im.src = asset.operator(o.name) } }} />
                  </button>
                {/each}
                {#if rr.skin === null}<span class="miss">没认出，点一个</span>{/if}
              </div>
            {/if}
            {#if o.skills.length > 1 || o.modules?.length}
            <div class="mdo">
              {#if o.skills.length > 1}
                <span class="cl">技能</span>
                {#each o.skills as k (k.id)}
                  <button class="opt" class:on={dd.skill === k.id} title={k.name} onclick={() => pick('skill', k.id)}>
                    <img src={asset.skill(k.id)} alt={k.name} />{#if !rr && changed && k.id === o.defaultSkill}<em title="数据默认">原</em>{/if}
                  </button>
                {/each}
              {/if}
              {#if o.modules?.length}
                <span class="cl">模组</span>
                <button class="opt" class:on={dd.module === ''} title="不带模组" onclick={() => pick('module', '')}><img src={asset.moduleNone} alt="不带模组" />{#if !rr && changed && !o.defaultModule}<em title="数据默认">原</em>{/if}</button>
                {#each o.modules as k (k.id)}
                  <button class="opt" class:on={dd.module === k.id} title={k.name} onclick={() => pick('module', k.id)}>
                    <img src={asset.module(k.id)} alt={k.name} />{#if !rr && changed && k.id === o.defaultModule}<em title="数据默认">原</em>{/if}
                  </button>
                {/each}
              {/if}
              {#if rr && (rr.skill === null || rr.module === null)}<span class="miss">{rr.skill === null ? '技能' : '模组'}没认出</span>{/if}
            </div>
            {/if}
            {#if rr}
              <div class="mdo">
                <span class="cl">潜能</span>
                {#each [1, 2, 3, 4, 5, 6] as p (p)}
                  <button class="opt txt pot" class:on={rr.potential === p} onclick={() => roster.edit(o, { potential: p })}>{p}</button>
                {/each}
                {#if rr.potential === null}<span class="miss">没认出</span>{/if}
              </div>
            {/if}
            <p class="mdn">
              {[rr && o.skins?.find((k) => k.id === rr.skin)?.name, o.skills.find((k) => k.id === dd.skill)?.name, o.modules?.length ? (o.modules.find((k) => k.id === dd.module)?.name ?? '不带模组') : ''].filter(Boolean).join(' · ')}{#if rr}<span class="mdx">技能、模组也是加进阵容时的默认</span>{/if}
            </p>
          </div>
        {/if}
        {#if o.givesEquipment?.length}
          <div class="rel">
            <span class="tt">提供装备</span>
            <span class="rr">{#each o.givesEquipment as n (n)}<button class="eqc" onclick={() => showEq(n)}><img src={asset.equipment(n)} alt="" />{n}</button>{/each}</span>
          </div>
        {/if}
        <!-- 装备搭配（SA-29）：不做统计榜单，只给目标阵容里写好的候选，搭配经验看下面的 Tips -->
        <div class="rel">
          <span class="tt">装备搭配</span>
          <span class="rr">
            {#if tm?.equipment?.length}
              {#each tm.equipment as x (x.name)}<button class="eqc" class:out={x.priority} title={x.priority ? '目标阵容里标了优先' : '目标阵容里的候选'} onclick={() => showEq(x.name)}><img src={asset.equipment(x.name)} alt="" />{x.name}</button>{/each}
              <span class="sub2">目标阵容的候选；更多搭配经验见下方 Tips</span>
            {:else}
              <span class="sub2">暂无可靠的配装统计，搭配经验见下方 Tips，也可以自己记一条</span>
            {/if}
          </span>
        </div>
        <SearchForecast mode={o.name === '伊桑' ? 'ethan' : 'operator'} name={o.name} onpick={showOp} />
      </div>
      <div class="actions">
        <button class="btn" class:on={app.tracked.has(o.name)} onclick={() => app.toggleTracked(o.name)}>
          {#if app.tracked.has(o.name)}<Icon name="starFill" size={15} />追踪中{:else}<Icon name="star" size={15} />追踪{/if}
        </button>
        {#if app.target}
          <button class="btn" class:on={inTarget} onclick={() => app.toggleMember(o.name)}>
            {#if inTarget}<Icon name="check" size={15} />在目标里{:else}<Icon name="add" size={15} />加入目标{/if}
          </button>
        {/if}
      </div>
      <p class="note">追踪的干员在商店里标记，顶栏点一下就能取消；加入目标会同时追踪</p>
      <div class="minor">
        <button class:fav={app.focusOps.has(o.name)} onclick={() => app.toggleFocusOp(o.name)}>
          <Icon name={app.focusOps.has(o.name) ? 'heartFill' : 'heart'} size={13} />{app.focusOps.has(o.name) ? '已特别关注' : '特别关注'}
        </button>
        <button class:bad={banned} onclick={() => app.toggleBanned(o.name)}>
          <Icon name="forbid" size={13} />{banned ? '解除本局禁用' : '标记本局禁用'}
        </button>
        <button onclick={() => openGraph({ kind: 'operator', name: o.name })}>
          <Icon name="focus" size={13} />在图谱中查看
        </button>
      </div>
    {:else if d.kind === 'equipment'}
      {@const e = app.eq(d.name)}
      {@const inTarget = !!app.active?.equipment.includes(e.name)}
      {@const trk = app.trackedEq.has(e.name)}
      <div class="body">
        <div class="trait"><span class="tt">普通</span><GameText text={e.normal} /></div>
        {#if e.elite}
          <div class="trait"><span class="tt">精锐</span><GameText text={e.elite} compare={e.normal} /></div>
        {:else}
          <div class="trait"><span class="tt">精锐</span><span class="none">没有进阶效果</span></div>
        {/if}
        {#if e.fuse}
          <div class="rel">
            <span class="tt">合成</span>
            <span class="rr">
              <i>+</i><button class="eqc" onclick={() => showEq(e.fuse!.with)}><img src={asset.equipment(e.fuse.with)} alt="" />{e.fuse.with}</button>
              <i>→</i><button class="eqc out" onclick={() => showEq(e.fuse!.result)}><img src={asset.equipment(e.fuse.result)} alt="" />{e.fuse.result}</button>
            </span>
          </div>
        {/if}
        {#if e.transformBond}
          {@const id = e.transformBond}
          <div class="rel">
            <span class="tt">变形</span>
            <span class="rr"><i>+</i><span class="tag">变形同构体</span><i>→</i><BondIcon {id} size={16} badge on onclick={() => showCov(id)} oncontext={(event) => showCovMenu(event, id)} /></span>
          </div>
        {/if}
        {#if e.sources?.length}
          <div class="rel">
            <span class="tt">来源</span>
            <span class="rr">{#each e.sources as n (n)}<OpTile name={n} size={32} onclick={() => showOp(n)} oncontext={(event) => showOpMenu(event, n)} />{/each}</span>
          </div>
        {/if}
        <!-- 由哪两件合成（SA-35）：原来只在材料那边写，成品这边反过来列 -->
        {#each app.catalog.equipment.filter((x) => x.fuse?.result === e.name) as src (src.name)}
          <div class="rel">
            <span class="tt">合成自</span>
            <span class="rr">
              <button class="eqc" onclick={() => showEq(src.name)}><img src={asset.equipment(src.name)} alt="" />{src.name}</button>
              <i>+</i><button class="eqc" onclick={() => showEq(src.fuse!.with)}><img src={asset.equipment(src.fuse!.with)} alt="" />{src.fuse!.with}</button>
            </span>
          </div>
        {/each}
        {#if SEARCH_ITEMS.includes(e.name)}<SearchForecast mode="item" onpick={showOp} />{/if}
      </div>
      <div class="actions">
        <button class="btn" class:on={trk} onclick={() => app.toggleTrackedEq(e.name)}>
          {#if trk}<Icon name="starFill" size={15} />追踪中{:else}<Icon name="star" size={15} />追踪{/if}
        </button>
        {#if app.target}
          <button class="btn" class:on={inTarget} onclick={() => app.toggleTargetEq(e.name)}>
            {#if inTarget}<Icon name="check" size={15} />在目标里{:else}<Icon name="add" size={15} />加入目标{/if}
          </button>
        {/if}
      </div>
      <p class="note">追踪的装备在商店里标记，顶栏点一下就能取消；加入目标会同时追踪</p>
    {:else if d.kind === 'covenant'}
      {@const c = app.cov(d.id)}
      {@const mc = app.matchCovenant(c.id)}
      {@const pool = diyPool()}
      {@const all = app.catalog.operators.filter((o) => o.core.includes(c.id) || o.extra.includes(c.id)).sort((a, b) => a.tier - b.tier)}
      <!-- 自选干员只列本局选的（或自选编队里的）；没读到时列全部 -->
      {@const members = all.filter((o) => !o.diy || !pool || pool.names.has(o.name))}
      {@const hiddenDiy = all.length - members.length}
      {@const out = members.filter((o) => app.banned.has(o.name))}
      <div class="body">
        {#each c.effects as e, i (i)}
          <div class="trait"><span class="tt">{e.condition ? '条件' : '基础'}</span><span>{#if e.condition}<b class="cond">&lt;{e.condition}&gt;</b> {/if}<GameText text={e.text} /></span></div>
        {/each}
        <!-- 有干员被禁时分两组：能用的在前，被禁的单独放后面 -->
        {#each out.length ? [{ label: '本局可用', list: members.filter((o) => !app.banned.has(o.name)), bad: false }, { label: '本局禁用', list: out, bad: true }] : [{ label: '', list: members, bad: false }] as grp (grp.label)}
          {#if grp.label}<div class="mgh" class:bad={grp.bad}>{grp.label}<b class="term">{grp.list.length}</b></div>{/if}
          <div class="members">
            {#each grp.list as o (o.name)}
              <OpTile name={o.name} size={40} tier onclick={() => showOp(o.name)} oncontext={(event) => showOpMenu(event, o.name)} />
            {:else}
              <span class="mnone">全被禁用了</span>
            {/each}
          </div>
        {/each}
        {#if hiddenDiy}<p class="mhide">自选干员只列{pool?.from === 'match' ? '本局选的' : '你自选编队里的'}，另有 {hiddenDiy} 名没列出</p>{/if}
      </div>
    {:else if d.kind === 'enemy'}
      {@const en = enemyById(d.id)}
      {@const bs = (app.catalog.bounties ?? []).filter((b) => b.enemyId === en.id || b.enemyName === en.name).sort((a, b) => Number(a.kind === 'perfect') - Number(b.kind === 'perfect') || b.coin - a.coin)}
      <!-- 悬赏（任务 201）：这只敌人能被选成悬赏时，列出每一档的奖励 -->
      {#if bs.length}
        <div class="hph"><b>悬赏</b><em>悬赏决策里选了它，自己的作战多出它，打掉拿资金</em></div>
        <div class="btys" style:--coin="url({asset.hud('s_icon_gold')})">
          {#each bs as b (b.id)}
            <div class="bty">
              <span class="bc" class:zero={!b.coin}>{#if b.coin}<i></i>+{b.coin}{:else}0{/if}</span>
              <span class="bt"><b>{b.name}</b><small>{b.text}</small></span>
            </div>
          {/each}
        </div>
      {/if}
      <!-- 简单资料：基础属性一行排开，能力逐条；更细的（各级数值、关卡出现位置）去 PRTS 看 -->
      {#if buffMode && statRound}
        <div class="hph">
          <b>第 {statRound} 回合属性</b><em>{buffMode.name}，已算上回合加成</em>
          <span class="rstep">
            <button aria-label="上一回合" disabled={statRound <= 1} onclick={() => (pickRound = statRound - 1)}><Icon name="arrowLeft" size={14} /></button>
            <button aria-label="下一回合" disabled={statRound >= buffTable!.length} onclick={() => (pickRound = statRound + 1)}><Icon name="arrowRight" size={14} /></button>
          </span>
        </div>
      {:else}
        <div class="hph"><b>基础属性</b><em>{app.match.mode ? `${app.match.mode.name}还没有回合加成数据` : '进了对局会按模式和回合算上加成'}</em></div>
      {/if}
      <div class="stats">
        {#each enemyStats(en) as [k, v, base] (k)}
          <div class="st"><span>{k}</span><b class="term">{v}</b>{#if v !== base}<i class="base">基础 {base}</i>{/if}</div>
        {/each}
      </div>
      {#if en.abilities.length}
        <div class="body">
          {#each en.abilities as a, i (i)}
            <div class="trait"><span class="tt term">{String(i + 1).padStart(2, '0')}</span><GameText text={a} /></div>
          {/each}
        </div>
      {/if}
      {#if en.description}<p class="note">{en.description}</p>{/if}
    {:else if d.kind === 'boss'}
      {@const b = app.catalog.bosses.find((x) => x.id === d.id)!}
      <div class="body">
        {#each b.abilities as a, i (i)}
          <div class="trait"><span class="tt term">{String(i + 1).padStart(2, '0')}</span><GameText text={a} /></div>
        {/each}
      </div>
      <BossRoutes bossId={b.id} />
      <!-- 血量：单人按规程等级排成网格，联机四档一行；本局模式高亮 -->
      {#each [['single', '单人'], ['multi', '联机']] as [g, label] (g)}
        {@const rows = b.hp.filter((h) => h.group === g)}
        {#if rows.length}
          <div class="hph"><b>血量 · {label}</b>{#if b.hidingCore}<em>下行为隐秘核心</em>{/if}</div>
          <div class="hp" class:multi={g === 'multi'}>
            {#each rows as h (h.mode)}
              <div class="hc" class:cur={app.match.mode?.id === h.mode}>
                <span class="hm">{h.name.replace('规程等级', 'Lv.').replace('模拟', '')}</span>
                <b>{fmtHp(h.hp)}</b>
                {#if h.coreHp}<small>{fmtHp(h.coreHp)}</small>{/if}
              </div>
            {/each}
          </div>
        {/if}
      {/each}
    {/if}
    <!-- Tips（436）：每种详情都有，放在最后 -->
    {#key d}<TipsBlock target={d.kind === 'operator' || d.kind === 'equipment' ? { kind: d.kind, id: d.name } : { kind: d.kind, id: d.id }} />{/key}
    </div>
  </aside>
{/if}

<style>
  .scrim {
    position: absolute;
    inset: 0;
    background: var(--scrim);
    /* 详情盖在编辑器、导入、挑选面板上面：编辑阵容时也能看干员详情（编辑器 20/21） */
    z-index: 30;
  }
  .sheet {
    position: absolute;
    left: 0;
    right: 0;
    bottom: 0;
    max-height: 72%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
    z-index: 31;
    background:
      var(--noise),
      linear-gradient(180deg, var(--sheet-top), var(--sheet-bottom) 120px);
    box-shadow:
      0 -1px 0 var(--line),
      var(--stack),
      0 -12px 30px rgb(var(--shade-rgb) / 0.6);
  }
  /* 叠层：下面每压着一层，顶上多露一道窄边（往里收、颜色更暗），和面板之间隔一道深缝。
     三种皮肤的面板阴影里都接了 --stack */
  .sheet {
    --stack: 0 0 #0000;
    --stack-gap: var(--bg-0);
    --stack-bg: var(--bg-3);
    --stack-bg2: var(--bg-2);
    --stack-line: var(--line-strong);
    --card1: 0 -1px 0 var(--stack-gap), 0 -19px 0 -14px var(--stack-bg), 0 -20px 0 -14px var(--stack-line);
    --card2: 0 -36px 0 -26px var(--stack-bg2), 0 -37px 0 -26px var(--stack-line);
  }
  :global([data-skin='closure']) .sheet {
    --stack-bg: var(--win-bar-shade);
    --stack-bg2: #171c7a;
    --stack-line: var(--win-frame);
  }
  :global([data-skin='ursus']) .sheet {
    --stack-bg: #3a2f28;
    --stack-bg2: #2c241f;
    --stack-line: rgb(var(--rust-rgb) / 0.8);
  }
  .l2 {
    --stack: var(--card1);
  }
  .l3 {
    --stack: var(--card1), var(--card2);
  }
  .sheet::before {
    content: '';
    position: absolute;
    top: 0;
    left: 12px;
    width: 64px;
    height: 2px;
    background: var(--mint);
    box-shadow: var(--mint-glow);
  }
  /* 可露希尔：这一行是窗口标题栏，占位置、接点击；拖动条不要 */
  :global([data-skin='closure']) .grip {
    display: none;
  }
  .grip {
    display: block;
    width: 32px;
    height: 3px;
    margin: 8px auto 0;
    background: var(--bg-4);
  }
  /* 标题块：拖动条、头像和名字，关闭按钮在右上角；下面的说明自己滚 */
  .bar {
    position: relative;
    padding: 0 12px;
  }
  .bar .hero {
    margin-top: 8px;
  }
  .x {
    position: absolute;
    top: 8px;
    right: 8px;
    width: 26px;
    height: 26px;
    display: grid;
    place-items: center;
    color: var(--fg-3);
  }
  .x:hover {
    color: var(--fg-1);
    background: var(--bg-4);
  }
  .hero {
    display: flex;
    gap: 12px;
    align-items: center;
    padding-right: 28px;
  }
  .pic {
    width: 76px;
    height: 76px;
    flex: none;
    background: var(--bg-3);
    box-shadow:
      inset 0 0 0 1px var(--line),
      inset 0 -3px 0 var(--c);
    overflow: hidden;
  }
  .pic img {
    width: 100%;
    height: 100%;
    object-fit: cover;
  }
  .pic.eqp img {
    object-fit: contain;
    padding: 10px;
  }
  .meta {
    display: flex;
    flex-direction: column;
    gap: 6px;
    min-width: 0;
    align-items: flex-start;
  }
  .nm {
    display: flex;
    align-items: center;
    gap: 6px;
  }
  h3 {
    margin: 0;
    font-size: var(--fs-2xl);
  }
  .kind,
  .sub {
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .bonds {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
  }
  .warn {
    font-size: var(--fs-sm);
    color: var(--fg-0);
    background: var(--red);
    padding: 1px 6px;
  }
  .obtain {
    font-size: var(--fs-sm);
    color: var(--gold);
    padding: 1px 6px;
    box-shadow: inset 0 0 0 1px rgb(var(--gold-rgb) / 0.45);
  }
  .leader {
    font-size: var(--fs-sm);
    font-weight: var(--fw-bold);
    padding: 1px 8px;
    color: var(--gold-ink);
    background: var(--gold);
  }
  .body {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin-top: 12px;
  }
  .trait.col {
    flex-direction: column;
    gap: 4px;
  }
  .lv {
    display: flex;
    gap: 8px;
  }
  .lt {
    flex: none;
    align-self: flex-start;
    margin-top: 2px;
    font-size: var(--fs-xs);
    line-height: 1;
    padding: 3px 5px;
    color: var(--fg-3);
    box-shadow: inset 0 0 0 1px var(--line);
  }
  .lt.el {
    color: var(--tier-6);
    box-shadow: inset 0 0 0 1px rgb(var(--tier-6-rgb) / 0.5);
  }
  .trait {
    display: flex;
    gap: 8px;
    font-size: var(--fs-md);
    line-height: 1.55;
    color: var(--fg-2);
    padding: 6px 8px;
    background: var(--well);
  }
  .tt {
    flex: none;
    min-width: 4.2em;
    font-size: var(--fs-sm);
    font-weight: var(--fw-bold);
    color: var(--fg-1);
    padding-top: 1px;
  }
  .cond {
    color: var(--gold);
    font-weight: var(--fw-semi);
  }
  .none {
    color: var(--fg-4);
  }
  /* 商店购买价：金币图标 + 数字，跟在名字后面 */
  .price {
    display: inline-flex;
    align-items: center;
    gap: 3px;
    margin-left: 8px;
    font-family: var(--font-term);
    font-size: var(--fs-base);
    color: var(--gold);
  }
  .price i {
    width: 14px;
    height: 14px;
    background: var(--coin) center / contain no-repeat;
  }
  .price small {
    margin-left: 2px;
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .role {
    align-self: center;
    font-size: var(--fs-xs);
    line-height: 1;
    padding: 3px 5px;
    color: var(--fg-2);
    box-shadow: inset 0 0 0 1px var(--line-hi);
  }
  .role:first-of-type {
    margin-left: 4px;
  }
  .rate {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    align-self: flex-start;
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .rate :global(svg) {
    color: var(--gold);
  }
  .rate b {
    font-family: var(--font-term);
    color: var(--gold);
  }
  .rate em {
    font-style: normal;
    color: var(--mint);
  }
  .rate:hover em {
    text-decoration: underline;
  }
  .tl {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .sub2 {
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .rel {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: var(--fs-base);
    padding: 6px 8px;
    border: 1px dashed var(--line);
  }
  .rr {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
  }
  .rr i {
    font-style: normal;
    color: var(--fg-4);
  }
  .eqc {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 26px;
    padding: 0 8px 0 3px;
    color: var(--fg-1);
    background: var(--bg-2);
    box-shadow: inset 0 calc(var(--edge) * -1) 0 var(--fg-4);
  }
  .eqc:hover {
    background: var(--bg-3);
  }
  .eqc.out {
    box-shadow: inset 0 calc(var(--edge) * -1) 0 var(--gold);
  }
  .eqc img {
    width: 20px;
    height: 20px;
    object-fit: contain;
  }
  .tag {
    font-size: var(--fs-sm);
    padding: 2px 6px;
    color: var(--mint);
    box-shadow: inset 0 0 0 1px var(--mint);
  }
  .hph {
    display: flex;
    align-items: baseline;
    gap: 8px;
    margin: 14px 0 6px;
    font-size: var(--fs-base);
  }
  .hph em {
    font-style: normal;
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .hp {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(62px, 1fr));
    gap: 2px;
  }
  .hp.multi {
    grid-template-columns: repeat(4, 1fr);
  }
  .hc {
    display: flex;
    flex-direction: column;
    align-items: center;
    padding: 4px 2px;
    background: var(--well);
    font-variant-numeric: tabular-nums;
  }
  .hc.cur {
    background: rgb(var(--gold-rgb) / 0.14);
    box-shadow: inset 0 0 0 1px var(--gold);
  }
  .hm {
    font-size: var(--fs-xs);
    color: var(--fg-4);
  }
  .hc b {
    font-size: var(--fs-md);
    color: var(--fg-1);
  }
  .hc small {
    font-size: var(--fs-xs);
    color: var(--gold);
  }
  .mgh {
    display: flex;
    align-items: baseline;
    gap: 5px;
    margin-top: 12px;
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .mgh b {
    color: var(--mint);
  }
  .mhide {
    margin: 2px 0 0;
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .mgh.bad,
  .mgh.bad b {
    color: var(--red);
  }
  .mnone {
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .members {
    display: flex;
    flex-wrap: wrap;
    gap: 8px 6px;
    margin-top: 6px;
  }
  .actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    margin-top: 12px;
  }
  .btn {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: var(--fs-md);
    font-weight: var(--fw-bold);
    padding: 6px 11px;
    color: var(--fg-1);
    background: var(--bg-4);
  }
  .btn:hover {
    background: var(--bg-5);
  }
  .btn.on {
    color: var(--mint-ink);
    background: var(--mint);
  }
  .minor {
    display: flex;
    gap: 12px;
    margin-top: 10px;
    padding-top: 10px;
    border-top: 1px solid var(--line-soft);
  }
  .minor button {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: var(--fs-base);
    color: var(--fg-3);
  }
  .minor button:hover {
    color: var(--fg-1);
  }
  .minor button.fav,
  .enp img {
    object-fit: contain;
    padding: 4px;
  }
  .lvtag {
    font-size: var(--fs-sm);
    font-weight: var(--fw-bold);
    padding: 1px 8px;
    color: var(--fg-2);
    background: var(--bg-4);
  }
  .lvtag.elite {
    color: var(--fg-0);
    background: var(--red);
  }
  .lvtag.boss {
    color: var(--gold-ink);
    background: var(--gold);
  }
  .etags {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
  }
  .etags em {
    font-style: normal;
    font-size: var(--fs-sm);
    padding: 0 6px;
    color: var(--fg-2);
    box-shadow: inset 0 0 0 1px var(--line);
  }
  .etags em.mag {
    color: var(--mint);
    box-shadow: inset 0 0 0 1px var(--mint-lo);
  }
  .stats {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(70px, 1fr));
    gap: 2px;
    margin-bottom: 10px;
  }
  .st {
    display: flex;
    flex-direction: column;
    gap: 1px;
    padding: 5px 8px;
    background: var(--bg-1);
  }
  .st span {
    font-size: var(--fs-2xs);
    color: var(--fg-4);
  }
  .st b {
    font-size: var(--fs-md);
    color: var(--fg-1);
  }
  .st .base {
    font-style: normal;
    font-size: var(--fs-2xs);
    color: var(--fg-4);
  }
  .rstep {
    display: inline-flex;
    gap: 2px;
    margin-left: auto;
  }
  .rstep button {
    width: 22px;
    height: 22px;
    display: grid;
    place-items: center;
    color: var(--fg-3);
    background: var(--bg-3);
  }
  .rstep button:hover:not(:disabled) {
    color: var(--fg-1);
    background: var(--bg-4);
  }
  .rstep button:disabled {
    opacity: 0.35;
  }
  .favbtn.fav {
    color: var(--gold);
  }
  .favbtn {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: var(--fs-base);
    color: var(--fg-3);
  }
  .favbtn:hover {
    color: var(--fg-1);
  }
  .minor button.bad {
    color: var(--red);
  }
  .note {
    margin: 6px 0 0;
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .cfgl {
    font-size: var(--fs-sm);
    color: var(--mint);
  }
  .mydef {
    padding: 6px 8px;
    border: 1px dashed var(--line);
  }
  .mdh {
    display: flex;
    align-items: baseline;
    gap: 6px;
  }
  .chg {
    font-style: normal;
    font-size: var(--fs-xs);
    padding: 0 4px;
    color: var(--mint-ink);
    background: var(--mint);
  }
  .mdh .link {
    font-size: var(--fs-sm);
    color: var(--mint);
  }
  .hint {
    margin-left: auto;
    font-size: var(--fs-sm);
    color: var(--fg-4);
  }
  .mdo {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
    margin-top: 6px;
  }
  .cl {
    margin: 0 2px 0 6px;
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .cl:first-child {
    margin-left: 0;
  }
  .opt {
    position: relative;
    width: 30px;
    height: 30px;
    display: grid;
    place-items: center;
    background: var(--bg-2);
    box-shadow: inset 0 0 0 1px var(--line);
  }
  .opt img {
    width: 24px;
    height: 24px;
  }
  .opt.txt {
    width: auto;
    padding: 0 8px;
    font-size: var(--fs-sm);
    color: var(--fg-2);
  }
  .opt.on {
    box-shadow: inset 0 0 0 1.5px var(--mint);
    background: var(--mint-tint);
  }
  .opt em {
    position: absolute;
    right: -3px;
    top: -6px;
    padding: 0 2px;
    font-style: normal;
    font-size: var(--fs-3xs);
    line-height: 11px;
    color: var(--fg-1);
    background: var(--bg-4);
  }
  .mdn {
    margin: 4px 0 0;
    font-size: var(--fs-sm);
    color: var(--fg-3);
  }
  .mydef.mine {
    border-style: solid;
    border-color: rgb(var(--mint-rgb) / 0.35);
  }
  .opt.skin {
    width: 34px;
    height: 34px;
    overflow: hidden;
  }
  .opt.skin img {
    width: 100%;
    height: 100%;
    object-fit: cover;
  }
  .opt.pot {
    min-width: 24px;
    padding: 0 6px;
    font-variant-numeric: tabular-nums;
  }
  .miss {
    margin-left: 4px;
    font-size: var(--fs-xs);
    color: var(--gold);
  }
  .mdx {
    margin-left: 8px;
    color: var(--fg-4);
  }
  /* 敌人详情里的悬赏 */
  .btys {
    display: flex;
    flex-direction: column;
    gap: 2px;
    margin-bottom: 10px;
  }
  .bty {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 5px 8px;
    background: var(--bg-2);
  }
  .bc {
    flex: none;
    min-width: 40px;
    display: flex;
    align-items: center;
    gap: 3px;
    font-size: var(--fs-lg);
    font-weight: var(--fw-bold);
    color: var(--gold);
    font-variant-numeric: tabular-nums;
  }
  .bc.zero {
    color: var(--fg-4);
  }
  .bc i {
    width: 14px;
    height: 14px;
    background: var(--coin) center / contain no-repeat;
  }
  .bt {
    display: flex;
    flex-direction: column;
    gap: 1px;
    min-width: 0;
  }
  .bt b {
    font-size: var(--fs-sm);
    color: var(--fg-1);
  }
  .bt small {
    font-size: var(--fs-xs);
    color: var(--fg-3);
    line-height: 1.4;
  }
</style>
