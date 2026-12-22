import { nextTick } from 'vue'

const exits = new Set<Promise<void>>()

// A route guard may approve navigation and dismiss a page together. Wait for
// its real transition end so the routed component isn't torn down mid-slide.
export function trackPageExit() {
  let done!: () => void
  const exit = new Promise<void>(resolve => { done = resolve })
  exits.add(exit)
  return () => {
    exits.delete(exit)
    done()
  }
}

export async function waitForPageExits() {
  await nextTick()
  await Promise.all(exits)
}
