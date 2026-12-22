<script setup lang="ts">
import mark from '../assets/mark.svg'
</script>

<template>
  <span class="product-name"><img :src="mark" alt="" width="31" height="31" />MailServer</span>
</template>

<style scoped>
.product-name {
  display: inline-flex;
  align-items: center;
  gap: 9px;
  color: var(--text);
  font: 700 20px/1.15 var(--font-family);
  letter-spacing: -.5px;
  white-space: nowrap;
}
</style>
