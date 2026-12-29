<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useRouter } from 'vue-router'
import { useI18n, useLocalization } from '@cocoar/vue-localization'
import { CoarButton, CoarCard } from '@cocoar/vue-ui'
import AuthBrand from '@/components/auth/AuthBrand.vue'
import { useLoginRedirect } from '@/composables/useLoginRedirect'
import { useAppConfigStore } from '@/stores/appconfig.store'
import { useAuthStore } from '@/stores/auth.store'

// ADR 0027 — /connect/authorize sends a signed-in user here when the app they came from
// is closed to them. `?redirect=` is that authorize request; the Modgud session goes on.
const { t, language } = useI18n()
const localization = useLocalization()!
const router = useRouter()
const appConfig = useAppConfigStore()
const authStore = useAuthStore()
const { redirectTarget } = useLoginRedirect()

const authorizeUrl = computed(() =>
  redirectTarget.value.startsWith('/connect/authorize?') ? redirectTarget.value : null)

onMounted(async () => {
  await Promise.all([
    appConfig.loadForLogin(redirectTarget.value),
    authStore.user ? undefined : authStore.fetchMe(),
  ])
})

async function toggleLanguage() {
  const next = language.value === 'de' ? 'en' : 'de'
  await localization.setLanguage(next)
  localStorage.setItem('language', next)
}

function useAnotherAccount() {
  router.push({ path: '/login', query: authorizeUrl.value ? { redirect: authorizeUrl.value } : {} })
}

/** Re-enters the authorize endpoint, which now hands `access_denied` to the app. */
function backToApp() {
  if (authorizeUrl.value) window.location.assign(`${authorizeUrl.value}&app_access_denied=1`)
}
</script>

<template>
  <main class="flex min-h-screen items-center justify-center bg-surface-50 p-4 relative">
    <button
      class="absolute top-4 right-4 text-xs text-surface-400 hover:text-surface-600 transition"
      @click="toggleLanguage"
    >
      {{ language === 'de' ? 'EN' : 'DE' }}
    </button>
    <div class="w-full max-w-md text-center">
      <AuthBrand class="mb-6" spacing="compact" />
      <CoarCard elevated class="space-y-4">
        <h1 class="text-2xl font-bold tracking-tight text-surface-800">
          {{ t('accessDenied.title', {}, 'No access to this app') }}
        </h1>
        <p class="text-sm text-surface-600">
          {{ t('accessDenied.body', {}, 'Your account is not assigned to this app. If you need access, ask your administrator.') }}
        </p>
        <p v-if="authStore.user" class="text-sm text-surface-500">
          {{ t('accessDenied.signedInAs', { user: authStore.user.UserName }, 'Signed in as {user}') }}
        </p>
        <CoarButton full-width @click="useAnotherAccount">
          {{ t('accessDenied.otherAccount', {}, 'Use another account') }}
        </CoarButton>
        <CoarButton v-if="authorizeUrl" variant="secondary" full-width @click="backToApp">
          {{ t('accessDenied.backToApp', {}, 'Back to the app') }}
        </CoarButton>
      </CoarCard>
    </div>
  </main>
</template>
