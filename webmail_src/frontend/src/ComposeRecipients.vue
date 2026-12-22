<script setup>
import { computed, ref } from 'vue'
import Icon from './Icon.vue'

const props = defineProps({
  id: { type: String, required: true },
  label: { type: String, required: true },
  required: Boolean,
  readonly: Boolean,
})
const model = defineModel({ type: String, required: true })
const input = ref(null)
const pending = defineModel('pending', { type: String, default: '' })
const error = ref('')
const addresses = computed(() => model.value.split(',').map(value => value.trim()).filter(Boolean))

function commit({ validate = false } = {}) {
  if (props.readonly) return true
  const entered = pending.value.split(/[,;，；\s]+/u).filter(Boolean)
  input.value.value = entered.join(',')
  if (!input.value.validity.valid) {
    input.value.value = pending.value
    error.value = '请输入有效的邮箱地址'
    return false
  }
  if (entered.length) {
    const unique = new Map()
    for (const address of [...addresses.value, ...entered]) {
      if (!unique.has(address.toLowerCase())) unique.set(address.toLowerCase(), address)
    }
    model.value = [...unique.values()].join(', ')
  }
  pending.value = ''
  error.value = validate && props.required && !entered.length && !addresses.value.length ? '请添加收件人' : ''
  return !error.value
}

function onEnter(event) {
  if (event.isComposing) return
  event.preventDefault()
  if (!props.readonly) commit()
}

function remove(index) {
  model.value = addresses.value.filter((_, position) => position !== index).join(', ')
  input.value?.focus()
}

defineExpose({ commit, focus: () => input.value?.focus() })
</script>

<template>
  <div :id="id + '-field'" class="field">
    <label :for="id">{{ label }}</label>
    <div class="recipient-addresses">
      <div v-for="(address, index) in addresses" :key="index" class="recipient-pill">
        <span>{{ address }}</span>
        <button v-if="!readonly" class="icon-button" type="button" :aria-label="`移除收件地址 ${address}`" @click="remove(index)"><Icon name="close" /></button>
      </div>
      <input v-if="!readonly" :id="id" ref="input" v-model="pending" type="email" multiple autocomplete="off"
        :aria-required="required" :aria-invalid="error ? 'true' : undefined"
        :aria-describedby="error ? id + '-error' : undefined"
        @keydown.enter="onEnter" @input="error = ''" @blur="commit()" />
      <p v-if="error" :id="id + '-error'" class="recipient-error" role="alert">{{ error }}</p>
    </div>
  </div>
</template>
