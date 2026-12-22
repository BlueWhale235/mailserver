<script setup>
defineProps({ name: { type: String, required: true } })

const paths = {
  logout: 'M14 5V3H4v18h10v-2 M10 12h11 m-4-4 4 4-4 4',
  settings: 'm9 3 .6-1h4.8l.6 2 2 .9 2-.4 2.4 4.1-1.5 1.5v2.1l1.5 1.5-2.4 4.1-2-.4-2 .9-.6 2H9.6l-.6-2-2-.9-2 .4-2.4-4.1 1.5-1.5v-2.1L2.6 8.7 5 4.6l2 .4 2-.9z M15.5 11.5a3.5 3.5 0 1 1-7 0 3.5 3.5 0 0 1 7 0',
  bookmark: 'M5 3h14v18l-7-4-7 4z',
  contacts: 'M4 3h16v18H4z M2 7h4 M2 12h4 M2 17h4 M10 9a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M8 17a4 4 0 0 1 8 0',
  calendar: 'M3 5h18v16H3z M3 10h18 M7 3v4 M17 3v4',
  folder: 'M2 6h8l2 2h10v12H2z',
  cloud: 'M6 18a4 4 0 0 1-1-8 7 7 0 0 1 13-1 4.5 4.5 0 0 1 0 9z',
  book: 'M3 4h7l2 2 2-2h7v15h-7l-2 2-2-2H3z',
  mail: 'M3 6h18v12H3z M3 7l9 6 9-6',
  inbox: 'M3 13l3-7h12l3 7v5H3z M3 13h5l2 2h4l2-2h5',
  star: 'm12 3 2.8 5.7 6.2.9-4.5 4.4 1.1 6.2-5.6-3-5.6 3 1.1-6.2L3 9.6l6.2-.9z',
  send: 'm3 4 18 8-18 8 3-8z M6 12h15',
  file: 'M6 3h8l4 4v14H6z M14 3v5h4 M9 13h6 M9 16h6',
  image: 'M3 4h18v16H3z M3 16l5-5 4 4 3-3 6 6 M16 8h.01',
  trash: 'M4 7h16 M6 7l1 13h10l1-13 M9 7V4h6v3 M10 10v7 M14 10v7',
  warning: 'm12 3 9 5v8l-9 5-9-5V8z M12 8v5 M12 16h.01',
  plus: 'M12 5v14 M5 12h14',
  search: 'M16 10a6 6 0 1 1-12 0 6 6 0 0 1 12 0z m-2 4 5 5',
  menu: 'M4 6h16 M4 12h16 M4 18h16',
  back: 'm11 5-7 7 7 7 M4 12h16',
  reply: 'm9 5-6 6 6 6 M3 11h10a6 6 0 0 1 6 6v2',
  replyAll: 'm8 5-6 6 6 6 M12 5l-6 6 6 6 M6 11h9a6 6 0 0 1 6 6v2',
  copy: 'M9 9h11v11H9z M15 6V4H4v11h2',
  print: 'M7 8V3h10v5 M7 17H4V8h16v9h-3 M7 14h10v7H7z M17 11h.01',
  read: 'm3 9 9-6 9 6v11H3z M3 9l9 6 9-6',
  forward: 'm15 5 6 6-6 6 M21 11H11a6 6 0 0 0-6 6v2',
  clip: 'M8 14l6-6a2 2 0 0 1 3 3l-8 8a4 4 0 0 1-5-5l9-9a5 5 0 0 1 7 7l-8 8',
  close: 'm6 6 12 12 M18 6 6 18',
  restore: 'M4 11a8 8 0 1 1 2 6 M4 5v6h6',
  filter: 'M4 6h16 M7 11h10 M10 16h4',
  more: 'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0z M7 12h.01 M12 12h.01 M17 12h.01',
  check: 'm4 12 5 5L20 6',
  window: 'M10 5H4v15h15v-6M14 4h6v6m0-6-9 9',
  tab: 'M3 5h18v14H3zM3 9h18m-12 0V5',
  chevron: 'm6 9 6 6 6-6',
}
</script>

<template>
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
    <path :d="paths[name]" />
  </svg>
</template>
