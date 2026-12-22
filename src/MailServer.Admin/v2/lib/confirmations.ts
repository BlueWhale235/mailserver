import { onBeforeUnmount, provide, shallowRef } from 'vue'
import { confirmationKey, type ConfirmationOptions } from '../../src/lib/useConfirmation'

export function provideConfirmations() {
  const question = shallowRef<(ConfirmationOptions & { message: string }) | null>(null)
  let respond: ((accepted: boolean) => void) | undefined

  function decide(accepted: boolean) {
    question.value = null
    respond?.(accepted)
    respond = undefined
  }

  provide(confirmationKey, (message, options) => {
    // Never let a second action approve an earlier pending request.
    if (respond) return false
    question.value = {
      title: '放弃未保存的修改？', accept: '放弃并离开', cancel: '继续编辑', ...options, message,
    }
    return new Promise<boolean>(resolve => { respond = resolve })
  })
  onBeforeUnmount(() => decide(false))

  return { question, decide }
}
