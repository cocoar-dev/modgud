import { readElementQuickProperties, type PageNode } from '@cocoar/vue-page-builder'

/** A sign-in method and the host actions a login page needs to offer it. */
export const LOGIN_METHOD_ACTIONS = {
  password: ['auth:login'],
  emailCode: ['auth:request-login-code', 'auth:verify-login-code'],
  passkey: ['auth:passkey'],
  magicLink: ['auth:magic-link'],
} as const

export type LoginMethod = keyof typeof LOGIN_METHOD_ACTIONS

/**
 * The host action a page element triggers. The properties panel keeps it in the element's
 * code, where it wins over `props.action`; older documents and the built-in ones have it
 * in `props`. An action that only an author's own code assigns is not visible here.
 */
export function pageNodeAction(node: unknown): string | undefined {
  if (!node || typeof node !== 'object') return undefined
  const n = node as { props?: { action?: unknown }, elementCode?: unknown }
  const panel = typeof n.elementCode === 'string'
    ? readElementQuickProperties(n.elementCode)['props.action']
    : undefined
  const action = panel ?? n.props?.action
  return typeof action === 'string' ? action : undefined
}

function collectActions(node: unknown, into: Set<string>) {
  if (!node || typeof node !== 'object') return
  const action = pageNodeAction(node)
  if (action) into.add(action)
  const { children } = node as { children?: unknown }
  if (Array.isArray(children)) for (const child of children) collectActions(child, into)
}

/**
 * B10-PA02 — the sign-in methods a custom login page cannot offer because it lacks their
 * actions. An app that allows only those methods leaves its users without a way in on this
 * page (only `?safemode=1` helps), so the editor warns before publishing.
 */
export function loginPageMissingMethods(schema: PageNode | null | undefined): LoginMethod[] {
  const actions = new Set<string>()
  collectActions(schema, actions)
  return (Object.keys(LOGIN_METHOD_ACTIONS) as LoginMethod[])
    .filter((method) => LOGIN_METHOD_ACTIONS[method].some((action) => !actions.has(action)))
}
