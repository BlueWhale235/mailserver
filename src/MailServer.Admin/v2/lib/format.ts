export function count(value: number | null | undefined) {
  return value == null ? '—' : value.toLocaleString('zh-CN')
}

export function bytes(value: number | null | undefined) {
  if (value == null || value < 0) return '—'
  if (!value) return '0 B'
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB']
  const index = Math.min(Math.floor(Math.log(value) / Math.log(1024)), units.length - 1)
  return (value / 1024 ** index).toLocaleString('zh-CN', { maximumFractionDigits: 1 }) + ' ' + units[index]
}

export function time(value: string | null | undefined, mode: 'date' | 'clock' | 'full' = 'full') {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  return date.toLocaleString('zh-CN', {
    dateStyle: mode === 'clock' ? undefined : 'short',
    timeStyle: mode === 'date' ? undefined : 'medium',
    hour12: false,
  })
}
