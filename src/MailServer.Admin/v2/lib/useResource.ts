import { onScopeDispose, ref, shallowRef } from 'vue'

// A newer filter, range or route always wins, even if requests finish out of order.
export function useResource<T>(read: () => Promise<T>) {
  const data = shallowRef<T | null>(null)
  const busy = ref(false)
  const error = ref('')
  let generation = 0
  function reset() {
    ++generation
    data.value = null
    error.value = ''
    busy.value = false
  }
  async function load() {
    const current = ++generation
    busy.value = true
    error.value = ''
    try {
      const result = await read()
      if (current === generation) data.value = result
    } catch (cause) {
      if (current === generation) {
        data.value = null
        error.value = cause instanceof Error ? cause.message : '数据读取失败，请重试。'
      }
    } finally {
      if (current === generation) busy.value = false
    }
  }
  onScopeDispose(() => { ++generation })
  return { data, busy, error, load, reset }
}
