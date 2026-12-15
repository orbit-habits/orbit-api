export const userAgent = 'orbit-agent-search-check'
export const endpoints = ['/health', '/health/jobs']
export const failuresOf = page => (page.status === 200 ? [] : [page.status])
export function headersOf(agent) {
  return { 'user-agent': agent }
}
