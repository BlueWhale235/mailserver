import { inject, type InjectionKey } from 'vue'

export interface ConfirmationOptions {
  title: string
  accept: string
  cancel?: string
}
export type ConfirmAction = (message: string, options?: ConfirmationOptions) => boolean | Promise<boolean>
export const confirmationKey: InjectionKey<ConfirmAction> = Symbol('admin.confirmation')

// V1 keeps its browser prompt. V2 supplies a page inside the current workspace.
export function useConfirmation() {
  return inject(confirmationKey, message => globalThis.confirm(message))
}
