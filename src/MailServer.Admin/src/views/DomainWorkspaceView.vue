<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'
import { usePermission } from '../composables/usePermission'
import AccountDirectoryView from './AccountDirectoryView.vue'
import DomainDetailView from './DomainDetailView.vue'

const route = useRoute()
const { can } = usePermission()
const domainId = computed(() => String(route.params.id))
const showDomainDetails = computed(() => route.name !== 'account-directory' || can('domain.read', domainId.value))
</script>

<template>
  <DomainDetailView v-if="showDomainDetails" :key="domainId" />
  <AccountDirectoryView v-else :key="domainId" />
</template>
