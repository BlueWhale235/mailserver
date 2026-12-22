<script setup lang="ts">
export interface Metric {
  title: string
  value: string | number
  icon: string
  tone: 'blue' | 'orange' | 'teal' | 'red' | 'violet' | 'slate'
  caption?: string
  to?: string
}
defineProps<{ items: Metric[] }>()
</script>

<template>
  <section class="metric-strip panel" aria-label="关键指标">
    <component :is="item.to ? 'router-link' : 'div'" v-for="item in items" :key="item.title" :to="item.to" class="metric">
      <span :class="'tint-' + item.tone"><v-icon size="21">{{ item.icon }}</v-icon></span>
      <div>
        <div class="metric-title">{{ item.title }}</div>
        <strong>{{ item.value }}</strong>
        <small v-if="item.caption">{{ item.caption }}</small>
      </div>
    </component>
  </section>
</template>

<style scoped>
.metric-strip { display: grid; grid-template-columns: repeat(v-bind('items.length'), minmax(0, 1fr)); }
.metric { display: flex; gap: clamp(9px, .9vw, 18px); align-items: center; padding: 12px clamp(13px, 1.5vw, 32px); position: relative; }
.metric + .metric::before { content: ''; position: absolute; inset: 17% auto 17% 0; width: 1px; background: var(--border); }
.metric > span { display: grid; place-items: center; border-radius: 9px; width: 39px; height: 39px; flex: none; }
.metric-title { font-size: 13px; color: var(--text-secondary); font-weight: 520; }
strong { display: block; color: var(--text); font-size: clamp(21px, 1.6vw, 27px); line-height: 1.38; font-variant-numeric: tabular-nums; letter-spacing: -.45px; overflow-wrap: anywhere; }
small { color: var(--text-muted); font-size: 11.5px; }
a.metric:hover { background: #f8fbff; }
a.metric:hover strong { color: var(--color-primary); }
@media (max-width: 1160px) { .metric { padding-inline: 12px; } .metric > span { width: 32px; height: 32px; } }
@media (max-width: 870px) {
  .metric-strip { grid-template-columns: repeat(auto-fit, minmax(145px, 1fr)); }
  .metric { padding: 10px 12px; }
  .metric:last-child:nth-child(odd) { grid-column: auto / -1; }
}
@media (max-width: 730px) {
  .metric-strip { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .metric:last-child:nth-child(odd) { grid-column: 1 / -1; }
  .metric + .metric:nth-child(odd)::before { display: none; }
  .metric:nth-child(n+3) { border-top: 1px solid var(--border); }
  .metric-title { font-size: 12px; }
  .metric { gap: 7px; }
  strong { font-size: 19px; }
  small { font-size: 11px; }
}
</style>
