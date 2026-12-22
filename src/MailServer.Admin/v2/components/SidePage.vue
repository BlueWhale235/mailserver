<script setup lang="ts">
import { computed, onBeforeUnmount, ref, useAttrs, useId, watch } from 'vue'
import { VDialog as NativeDialog } from 'vuetify/components'
import { useRoute } from 'vue-router'
import FlowArt from '../art/FlowArt.vue'
import { sidePageScene } from '../lib/pageHeading'
import { trackPageExit } from '../lib/pageMotion'

defineOptions({ inheritAttrs: false })

// Registered as VDialog in V2 only. The editor still owns the decision to
// close, including pending writes, dirty drafts and nested confirmations.
const props = defineProps<{
  modelValue?: boolean
  maxWidth?: number | string
  persistent?: boolean
  onRequestClose?: () => void
}>()
const emit = defineEmits<{
  'update:modelValue': [open: boolean]
  afterLeave: []
}>()
const attrs = useAttrs()
const route = useRoute()
const standard = ref(false)
const width = computed(() => Math.min(Number(props.maxWidth) || 560, 860))
const dismissible = computed(() => !props.persistent || !!props.onRequestClose)
function requestClose() {
  if (props.onRequestClose) props.onRequestClose()
  else if (!props.persistent) emit('update:modelValue', false)
}
const body = ref<globalThis.HTMLElement>()
const titleId = useId()
let opener: globalThis.HTMLElement | null = null
let releaseContent: (() => void) | undefined
let finishExit: (() => void) | undefined

watch(body, el => {
  if (!el) return
  const heading = el.querySelector('.v-card-title, .delivery-detail-title, h2')
  standard.value = !!heading?.matches('.v-card-title') && !heading.querySelector('button')
  if (heading && !attrs['aria-label'] && !attrs['aria-labelledby']) heading.id = titleId
}, { flush: 'post' })

watch(() => props.modelValue, (open, previous) => {
  if (open) {
    finishExit?.()
    finishExit = undefined
    if (document.activeElement instanceof globalThis.HTMLElement && document.activeElement !== document.body) {
      opener = document.activeElement
    }
  } else if (previous && body.value) {
    finishExit = trackPageExit()
  }
}, { immediate: true })

// Several editors clear the selected record in the same tick as closing.
// Let Vue detach its bindings now but keep the rendered page during the slide.
function retainPage(_el: globalThis.Element, done: () => void) {
  releaseContent = done
}
function finish() {
  releaseContent?.()
  releaseContent = undefined
  finishExit?.()
  finishExit = undefined
}
function afterLeave() {
  finish()
  if (opener?.isConnected && document.activeElement === document.body) {
    const active = document.querySelector('.side-page.v-overlay--active')
    if (!active || opener.closest('.side-page.v-overlay--active')) opener.focus({ preventScroll: true })
  }
  opener = null
  emit('afterLeave')
}
onBeforeUnmount(finish)
</script>

<template>
  <NativeDialog v-bind="$attrs" :model-value="modelValue" :persistent="!dismissible" scrollable no-click-animation
    class="side-page" :width="width" max-width="100%" :opacity="0.32" transition="page-slide"
    :aria-labelledby="$attrs['aria-labelledby'] ?? ($attrs['aria-label'] ? undefined : titleId)"
    @update:model-value="value => { if (!value) requestClose() }" @after-leave="afterLeave">
    <Transition :css="false" @leave="retainPage">
      <div v-if="modelValue" ref="body" class="side-page__body" :class="{ standard, dismissible }">
        <slot />
        <FlowArt v-if="standard" class="side-page__art" :scene="sidePageScene(route)" />
        <button v-if="standard && dismissible" type="button" class="icon-btn side-page__close" aria-label="关闭面板" @click="requestClose">
          <v-icon>mdi-close</v-icon>
        </button>
      </div>
    </Transition>
  </NativeDialog>
</template>
