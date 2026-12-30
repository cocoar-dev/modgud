import { computed, onBeforeUnmount, onMounted, ref, watch, type ComputedRef, type Ref } from 'vue'
import {
  breakpointForWidth,
  definePageRuntimeHost,
  usePageCodeRuntime,
  type PageNode,
} from '@cocoar/vue-page-builder'

// One host catalog for the whole security domain. Auth page documents receive
// no ambient network/storage capabilities; all privileged effects remain
// explicit CoarPageRenderer host actions owned by the corresponding view.
export const authRuntimeHost = definePageRuntimeHost({})

export function useAuthPageCodeRuntime(options: {
  pageId: string
  schema: Ref<PageNode> | ComputedRef<PageNode>
  context: ComputedRef<Record<string, unknown>>
}) {
  const width = ref(typeof window === 'undefined' ? 1280 : window.innerWidth)
  const updateWidth = () => { width.value = window.innerWidth }

  onMounted(() => window.addEventListener('resize', updateWidth, { passive: true }))
  onBeforeUnmount(() => window.removeEventListener('resize', updateWidth))

  const viewport = computed(() => ({
    width: width.value,
    breakpoint: breakpointForWidth(width.value),
  }))

  const runtime = usePageCodeRuntime({
    pageId: computed(() => options.pageId),
    schema: options.schema,
    context: options.context,
    viewport,
    runtimeHost: authRuntimeHost,
  })

  // A faulty element keeps its last good values and the page goes on, so nothing on it says
  // that the author's code failed. The list repeats on every run; log each error once.
  const logged = new Set<string>()
  watch(runtime.pageCodeErrors, (errors) => {
    for (const { nodeId, code, phase, message } of errors) {
      const line = `[auth-page] ${options.pageId}: ${code} code of "${nodeId}" failed to ${phase}: ${message}`
      if (logged.has(line)) continue
      logged.add(line)
      console.warn(line)
    }
  })

  return runtime
}
