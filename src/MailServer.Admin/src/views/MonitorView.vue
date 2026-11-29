<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from "vue";
import { api } from "../lib/api";
import PageHeader from "../components/PageHeader.vue";
import TrendChart from "../components/TrendChart.vue";

type Metric = "cpu" | "memory" | "read" | "write" | "receive" | "send";
type Sample = Record<Metric, number | null> & { at: string };
const panels: { title: string; unit: string; lines: [Metric, string][] }[] = [
  { title: "CPU", unit: "%", lines: [["cpu", "CPU 使用率"]] },
  { title: "内存", unit: "%", lines: [["memory", "内存使用率"]] },
  {
    title: "磁盘 I/O",
    unit: "KiB/s",
    lines: [
      ["read", "读取"],
      ["write", "写入"],
    ],
  },
  {
    title: "网络",
    unit: "KiB/s",
    lines: [
      ["send", "上行"],
      ["receive", "下行"],
    ],
  },
];
const rangeOptions = [1, 6, 24].map((value) => ({
  title: `最近 ${value} 小时`,
  value,
}));
const hours = ref(24);
const samples = ref<Sample[]>([]);
const times = computed(() => samples.value.map((p) => p.at));
const error = ref("");
const busy = ref(false);
let generation = 0;
let timer: ReturnType<typeof globalThis.setInterval>;
async function load() {
  const id = ++generation;
  busy.value = true;
  try {
    const result = await api<Sample[]>(`/monitor?hours=${hours.value}`);
    if (id === generation) {
      samples.value = result;
      error.value = "";
    }
  } catch (cause) {
    if (id === generation)
      error.value = cause instanceof Error ? cause.message : "监控数据读取失败";
  } finally {
    if (id === generation) busy.value = false;
  }
}
watch(hours, () => {
  samples.value = [];
  void load();
});
onMounted(() => {
  void load();
  timer = globalThis.setInterval(() => {
    if (!busy.value) void load();
  }, 60000);
});
onUnmounted(() => {
  generation++;
  globalThis.clearInterval(timer);
});
</script>
<template>
  <PageHeader title="监控">
    <v-select
      v-model="hours"
      :items="rangeOptions"
      class="range-select"
      aria-label="监控时间范围"
      hide-details
    />
    <v-btn
      variant="outlined"
      :loading="busy"
      prepend-icon="mdi-refresh"
      @click="load"
      >刷新</v-btn
    >
  </PageHeader>
  <v-alert v-if="error" type="error" variant="tonal">{{ error }}</v-alert>
  <div class="monitor-grid">
    <section v-for="panel in panels" :key="panel.title" class="monitor-card">
      <header>
        <h2>{{ panel.title }}</h2>
        <small v-if="times.length"
          >{{ new Date(times[0]!).toLocaleString("zh-CN") }} –
          {{
            new Date(times[times.length - 1]!).toLocaleTimeString("zh-CN")
          }}</small
        >
      </header>
      <TrendChart
        :title="panel.title"
        :times="times"
        :unit="panel.unit"
        :series="
          panel.lines.map(([key, name]) => ({
            name,
            data: samples.map((p) => p[key]),
          }))
        "
        area
      />
    </section>
  </div>
</template>
<style scoped>
.monitor-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}
.monitor-card {
  background: var(--surface);
  border: 1px solid var(--border);
  border-radius: 5px;
  min-width: 0;
  padding-bottom: 10px;
}
.monitor-card header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  padding: 14px 18px;
  border-bottom: 1px solid var(--border);
}
.monitor-card h2 {
  font-size: 16px;
}
.monitor-card small {
  color: var(--text-secondary);
  font-variant-numeric: tabular-nums;
}
.range-select {
  width: 12rem;
  flex: 0 0 auto;
}
@media (max-width: 850px) {
  .monitor-grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
