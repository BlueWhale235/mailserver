import { api } from '../../src/lib/api'
import { useResource } from './useResource'

interface SystemInfo {
  hostName: string
  operatingSystem: string
  architecture: string
  processorCount: number
  runtime: string
  version: string | null
  mode: 'all' | 'api'
  databaseProvider: string | null
  startedAt: string
}

export function useSystemInfo() {
  return useResource(() => api<SystemInfo>('/system/info'))
}
