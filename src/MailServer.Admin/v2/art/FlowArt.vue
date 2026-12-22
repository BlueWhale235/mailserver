<script setup lang="ts">
import { computed, useId } from 'vue'

// Draw a different route through the mail system for each workspace. IDs are
// scoped so the illustration can be reused in a dialog and a page at once.
export type Scene = 'overview' | 'domains' | 'accounts' | 'delivery' | 'security' | 'monitor' | 'operations' | 'performance' | 'system' | 'archive' | 'credentials' | 'rules' | 'certificates'
const props = defineProps<{ scene: Scene }>()
const id = useId()
const refId = (part: string) => '#' + id + '-' + part
const paint = (part: string) => 'url(' + refId(part) + ')'
const scenes: Record<Scene, [string, string, string, string, string]> = {
  overview: ['globe', 'letter', 'profile', 'cloud', 'inbox'],
  domains: ['globe', 'records', 'lock', 'network', 'cloud'],
  accounts: ['profile', 'letter', 'profile', 'inbox', 'users'],
  delivery: ['letter', 'letter', 'letter', 'plane', 'inbox'],
  security: ['letter', 'globe', 'profile', 'shield', 'cloud'],
  monitor: ['server', 'cloud', 'network', 'pulse', 'chart'],
  operations: ['records', 'letter', 'server', 'search', 'chart'],
  performance: ['server', 'letter', 'records', 'stopwatch', 'chart'],
  system: ['network', 'server', 'records', 'cloud', 'settings'],
  archive: ['letter', 'records', 'profile', 'inbox', 'server'],
  credentials: ['profile', 'records', 'lock', 'users', 'shield'],
  rules: ['letter', 'records', 'letter', 'settings', 'inbox'],
  certificates: ['globe', 'records', 'server', 'cloud', 'shield'],
}
const objects = computed(() => scenes[props.scene])
</script>

<template>
  <svg viewBox="0 0 390 100" xmlns="http://www.w3.org/2000/svg" aria-hidden="true" class="flow-art" stroke-linejoin="round" stroke-linecap="round" fill="none">
    <defs>
      <linearGradient :id="id + '-sky'" x1="0" y1="0" x2="0.4" y2="1">
        <stop stop-color="#f7fbff"/><stop offset="1" stop-color="#c6e1ff"/>
      </linearGradient>
      <linearGradient :id="id + '-azure'" x1="0" y1="0" x2="1" y2=".9">
        <stop stop-color="#6aa3ff"/><stop offset="1" stop-color="#2963dc"/>
      </linearGradient>
      <linearGradient :id="id + '-mint'" x1="0" y1="0" x2=".45" y2="1">
        <stop stop-color="#63d7bd"/><stop offset="1" stop-color="#12a780"/>
      </linearGradient>
      <linearGradient :id="id + '-trail'">
        <stop stop-color="#9bbfff" stop-opacity=".1"/><stop offset="1" stop-color="#6ea2f5" stop-opacity=".85"/>
      </linearGradient>
      <g :id="id + '-spark'">
        <path d="M0-8Q1-1 7 0Q1 1 0 8Q-1 1-7 0Q-1-1 0-8Z" fill="currentColor"/>
      </g>
      <g :id="id + '-letter'" stroke="currentColor" stroke-width="2.3">
        <rect x="-28" y="-19" width="56" height="39" rx="5" fill="white"/>
        <path d="m-27 17 24-18q3-3 6 0l24 18" fill="currentColor" fill-opacity=".15"/>
        <path d="m-27-15 24 18q3 2 6 0l24-18" fill="white"/>
        <path d="M-23-17H23L0 0Z" fill="currentColor" opacity=".09" stroke="none"/>
      </g>
      <g :id="id + '-globe'" stroke="currentColor" stroke-width="2.3">
        <circle r="25" fill="white"/><circle r="24" fill="currentColor" opacity=".11"/>
        <ellipse rx="11" ry="25"/><path d="M-24 0H24M0-24V24M-21-13Q0-6 21-13M-21 13Q0 6 21 13" stroke-width="2"/>
      </g>
      <g :id="id + '-profile'">
        <rect x="-24" y="-24" width="48" height="48" rx="13" stroke="currentColor" stroke-width="2" fill="white"/>
        <rect x="-22" y="-22" width="44" height="44" rx="11" fill="currentColor" opacity=".13"/>
        <circle cy="-7" r="8.5" fill="currentColor"/>
        <path d="M-16 13C-16-1 16-1 16 13Q16 17 10 17H-10Q-16 17-16 13" fill="currentColor"/>
      </g>
      <g :id="id + '-records'">
        <path d="M-17-24Q-17-27-13-27H6L19-14V23Q19 27 15 27H-13Q-17 27-17 23Z" fill="white" stroke="currentColor" stroke-width="2"/>
        <path d="M5-26V-13H18" stroke="currentColor" stroke-width="2" fill="currentColor" fill-opacity=".18"/>
        <path d="M-10-13H-3M-10-6H11M-10 1H11M-10 8H11M-10 15H5" stroke="currentColor" stroke-width="2.8"/>
      </g>
      <g :id="id + '-lock'">
        <path d="M-14 0V-11a14 14 0 0 1 28 0V0" stroke="currentColor" stroke-width="5"/>
        <rect x="-21" y="-6" width="42" height="31" fill="currentColor" rx="6"/>
        <circle r="5" cy="7" fill="white"/><path d="M0 9V16" stroke="white" stroke-width="4"/>
      </g>
      <g :id="id + '-check'">
        <circle r="12" :fill="paint('mint')" stroke="white" stroke-width="2.4"/>
        <path d="m-5 0 3.8 4L5-4" stroke="white" stroke-width="2.5"/>
      </g>
      <g :id="id + '-server'" stroke="#4e82cb" stroke-width="1.6">
        <g v-for="row in [0, 1, 2]" :key="row" :transform="'translate(0 ' + (row * 16 - 16) + ')'">
          <rect x="-23" y="-6.5" width="46" height="13" rx="3" :fill="paint('sky')"/>
          <rect x="-17.5" y="-1.8" width="12" height="3.6" rx="1.8" fill="#7da7e8" stroke="none"/>
          <circle cx="10" r="2.1" fill="#21b59d" stroke="none"/><circle cx="16" r="2.1" fill="#4f82d8" stroke="none"/>
        </g>
      </g>
      <g :id="id + '-stopwatch'" stroke="currentColor" stroke-width="2.3">
        <path d="M0-23V-31M17-16L24-23M21-26L27-20" stroke-width="4" />
        <rect x="-7" y="-38" width="14" height="6" rx="2" :fill="paint('azure')" />
        <circle cy="4" r="28" :fill="paint('sky')" />
        <circle cy="4" r="23" fill="white" stroke="#a5c7f4" stroke-width="1.4" />
        <path d="M-17 8A17.5 17.5 0 0 1 6-12.4" stroke="#24b99a" stroke-width="4" />
        <path d="M10-10A17 17 0 0 1 17 8" stroke="#f7b544" stroke-width="4" />
        <path d="m-4 8 17-17" stroke-width="3" />
        <circle cy="4" r="3.8" :fill="paint('azure')" stroke="white" stroke-width="1.2" />
        <path d="M-6 17H6" stroke-width="3" stroke="#a1c7f1" />
      </g>
      <g :id="id + '-cloud'">
        <path d="M-27 16A17 17 0 0 1-29-18a18 18 0 0 1 21-8C6-48 34-33 31-12a14 14 0 0 1-2 28Z" :fill="paint('sky')" stroke="#76a3e2" stroke-width="2.1"/>
        <path d="M-21-20Q-15-25-9-22M1-25Q13-36 22-24" stroke="white" stroke-width="3"/>
        <use :href="refId('server')" transform="translate(0 9) scale(.87)"/>
      </g>
      <g :id="id + '-inbox'">
        <path d="M-29-4L-3-24Q0-26 3-24L29-4V22H-29Z" fill="#6d9cef" stroke="#447bcc" stroke-width="1.8"/>
        <rect x="-20" y="-29" width="40" height="42" rx="3.5" fill="white" stroke="#7ca6df" stroke-width="1.5"/>
        <path d="M-13-20H1M-13-14H13M-13-8H6" stroke="#96b7ec" stroke-width="2.6"/>
        <path d="M-29-4 0 11 29-4V20Q29 23 26 23H-26Q-29 23-29 20Z" :fill="paint('sky')" stroke="#5081d7" stroke-width="1.8"/>
        <path d="m-27 22 21-14q6-4 12 0l21 14" fill="#dfedff" stroke="#608edd" stroke-width="1.5"/>
        <use :href="refId('check')" x="24" y="19"/>
      </g>
      <g :id="id + '-plane'">
        <path d="M-37-6 35-31 11 27-4 12-16 22-15 5Z" :fill="paint('azure')" stroke="#3168c9" stroke-width="1.3"/>
        <path d="m-15 5 50-36L-6 10-16 22Z" fill="#d7e8ff"/>
        <path d="M-6 10-16 22-4 12Z" fill="#2860bd"/>
        <path d="m-37-6 72-25L-15 5Z" fill="#a3c6ff" stroke="#4b82df" stroke-width="1.5"/>
      </g>
      <g :id="id + '-shield'">
        <path d="M0-33Q12-24 28-22C28 12 21 24 0 34-21 24-28 12-28-22Q-12-24 0-33Z" :fill="paint('sky')" stroke="#508bdf" stroke-width="2"/>
        <path d="M0-25Q9-19 21-17C21 4 18 17 0 27-18 17-21 4-21-17Q-9-19 0-25Z" :fill="paint('azure')"/>
        <path d="M0-25V27Q21 16 21-17Q10-19 0-25" fill="#1953c9" opacity=".42"/>
        <path d="M-10-1-2 7 12-8" stroke="white" stroke-width="4.5"/>
      </g>
      <g :id="id + '-network'">
        <use :href="refId('globe')" color="#508be1" transform="scale(1.18)"/>
        <use :href="refId('letter')" color="#159d88" transform="translate(19 14) scale(.72)"/>
      </g>
      <g :id="id + '-users'">
        <use :href="refId('profile')" color="#eca539" transform="translate(-20 -6) scale(.7)"/>
        <use :href="refId('profile')" color="#16ad92" transform="translate(20 -6) scale(.7)"/>
        <use :href="refId('profile')" color="#457adf" transform="translate(0 8) scale(.92)"/>
      </g>
      <g :id="id + '-chart'">
        <rect x="-34" y="-25" width="68" height="50" rx="5" stroke="#709ddb" stroke-width="1.8" fill="white"/>
        <path d="M-34-13V-20Q-34-25-29-25H29Q34-25 34-20V-13Z" :fill="paint('azure')"/>
        <path d="M-26-19h.1m5 0h.1m5 0h.1" stroke="white" stroke-width="2.5"/>
        <path d="M-23 16H25" stroke="#adbfda" stroke-width="1.4"/>
        <rect x="-20" y="6" width="7" height="9" rx="1" fill="#f3b147"/>
        <rect x="-9" y="-3" width="7" height="18" rx="1" fill="#729eee"/>
        <rect x="2" y="2" width="7" height="13" rx="1" fill="#95b8ee"/>
        <rect x="13" y="-7" width="7" height="22" rx="1" fill="#38b596"/>
      </g>
      <g :id="id + '-pulse'">
        <rect x="-33" y="-23" width="66" height="46" rx="6" :fill="paint('sky')" stroke="#6594d9" stroke-width="2"/>
        <path d="M-25 1H-12L-6-9 2 10 9-3 13 1H26" stroke="#2860dc" stroke-width="3"/>
        <path d="M0 24V29M-11 30H11" stroke="#6594d9" stroke-width="3"/>
      </g>
      <g :id="id + '-search'">
        <use :href="refId('records')" color="#6496de" x="-6" y="-3"/>
        <circle cx="9" cy="8" r="14" fill="#dcf5ee" fill-opacity=".88" stroke="#1fb49b" stroke-width="3.6"/>
        <path d="m19 19 12 12" stroke="#158b7e" stroke-width="6"/>
      </g>
      <g :id="id + '-settings'">
        <use :href="refId('server')" x="-6"/>
        <g transform="translate(16 13)">
          <circle r="14" fill="white" stroke="white" stroke-width="5"/>
          <circle r="13" stroke="#23ad98" stroke-width="7" stroke-dasharray="4.2 6" stroke-linecap="butt"/>
          <circle r="9" stroke="#23ad98" stroke-width="7"/>
        </g>
      </g>
    </defs>
    <path d="M62 20H100C146 20 127 49 183 49M41 50H184M69 81H97C133 81 148 55 183 55" :stroke="paint('trail')" stroke-width="9" opacity=".2"/>
    <path d="M66 20H98C144 20 128 46 172 46" stroke="#98bdf3" stroke-width="1.5"/>
    <path d="M41 50H171" stroke="#51bbab" stroke-width="2"/>
    <path d="M70 81H99C135 81 146 56 175 56" stroke="#eeba65" stroke-width="1.6"/>
    <path d="M85 13C154 13 131 39 167 39M72 88C141 88 136 64 162 64" stroke="#b2c9e9" stroke-dasharray="3 5" stroke-width="1.2"/>
    <circle cx="100" cy="20" r="3" fill="#78a2e9"/><circle cx="66" cy="50" r="3" fill="#46b7a6"/><circle cx="118" cy="78" r="3" fill="#edb14d"/>
    <path d="m167 42 8 4-8 4zm-1 4v8l7-4z" fill="#6a9ee6"/>
    <path d="M241 50H307" :stroke="paint('trail')" stroke-width="6"/>
    <path d="M302 43 315 50 302 57Z" fill="#5d94e6"/>
    <path d="M245 33C267 33 264 40 289 40" stroke="#60c7b1" stroke-width="1.6"/>
    <path d="M251 65C268 65 270 60 285 60" stroke="#eeb658" stroke-width="1.5"/>
    <circle cx="289" cy="40" r="2" fill="#60c7b1"/>
    <circle cx="285" cy="60" r="2.1" fill="#eeb658"/>
    <use :href="refId(objects[0])" transform="translate(47 20) scale(.58)" color="#4681da"/>
    <use :href="refId(objects[1])" transform="translate(21 50) scale(.63)" color="#16a08b"/>
    <use :href="refId(objects[2])" transform="translate(54 81) scale(.57)" color="#d89633"/>
    <ellipse cx="208" cy="86" rx="34" ry="3.5" fill="#e8eff9"/>
    <use :href="refId(objects[3])" transform="translate(207 50)" color="#487fdb"/>
    <use :href="refId(objects[4])" transform="translate(350 48) scale(.93)" color="#4484dc"/>
    <use :href="refId('spark')" transform="translate(151 15) scale(.72)" color="#6f9fee"/>
    <use :href="refId('spark')" transform="translate(161 21) scale(.42)" color="#84d1da"/>
    <use :href="refId('spark')" transform="translate(278 78) scale(.8)" color="#49c6a0"/>
    <use :href="refId('spark')" transform="translate(313 23) scale(.85)" color="#f4bc58"/>
    <use :href="refId('spark')" transform="translate(323 12) scale(.5)" color="#60b4d7"/>
    <circle cx="151" cy="82" r="2" fill="#75cfc3"/><circle cx="264" cy="20" r="2.5" fill="#8eb5eb"/>
  </svg>
</template>
