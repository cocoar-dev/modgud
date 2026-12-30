<script setup lang="ts">
import { keepUnchanged } from './appSettingsRoundTrip'
import { computed, onMounted, reactive, ref, watch } from 'vue'
import {
  CoarNotice,
  CoarTextInput, CoarNumberInput, CoarFormField, CoarCheckbox, CoarSelect, CoarButton, useDialog,
  CoarTabGroup, CoarTab, CoarMultiSelect,
} from '@cocoar/vue-ui'
import { useI18n } from '@cocoar/vue-localization'
import EditableStringList from '@/components/EditableStringList.vue'
import AuthRateLimitsEditor from '@/components/AuthRateLimitsEditor.vue'
import {
  emptyRateLimitOverrides, overridesFromUpdate, sparseRateLimitPolicies, SIGN_IN_POLICY_DEFAULTS,
  type OwnFactorNotOffered, type RateLimitEnforcementMode, type RateLimitOverrides,
  type SignInLevel, type SignInPolicyDto,
} from '@/models/realmSettings'
import { useGroupStore } from '@/stores/group.store'
import { useLoginProviderStore } from '@/stores/loginProvider.store'
import { useAppConfigStore } from '@/stores/appconfig.store'
import { useRealmSettingsStore } from '@/stores/realmSettings.store'
import { useAppPagesApi, type AppSlotDto } from '@/composables/usePagesApi'
import type { ApplicationSettingsDto } from '@/models/application'
import AssetPicker from '@/components/AssetPicker.vue'
import InfoTip from '@/components/InfoTip.vue'
import WellKnownFileDialog from '@/components/WellKnownFileDialog.vue'
import ColorField from '@/components/ColorField.vue'
import type { AssetDto } from '@/models/assets'
import BrandingPreview from '@/components/BrandingPreview.vue'
import EmailPreview from '@/components/EmailPreview.vue'
import DomainBoundBadge from '@/components/DomainBoundBadge.vue'

// ADR-0011 per-App settings override sections, extracted from the old standalone
// ApplicationSettingsModal so the single App modal (AppDetails) can carry them as a
// tab. The parent owns load + save; this component owns the form. Populate it via the
// `modelValue` prop (the App's current Settings) and read it back via the exposed
// `build()` — the exact same override/inherit shape the per-App settings doc uses.
const { t } = useI18n()
const dialog = useDialog()
const props = defineProps<{
  modelValue?: ApplicationSettingsDto | null
  applicationId?: string
  applicationName?: string
  applicationSlug?: string
  /** R1 — wraps a page selection, which stores the App's settings document, so the parent's
   *  held settings version stays current (see adoptOwnVersion). */
  keepSettingsVersion?: (write: () => Promise<unknown>) => Promise<unknown>
}>()

const groupStore = useGroupStore()
const loginProviderStore = useLoginProviderStore()
const appConfig = useAppConfigStore()
const activeTab = ref<'origin' | 'access' | 'registration' | 'signIn' | 'sessions' | 'grants' | 'rateLimits' | 'oauth' | 'sync' | 'pages'>('origin')

const groupOptions = ref<{ value: string; label: string }[]>([])
const loginProviderOptions = ref<{ value: string; label: string }[]>([])

// Per-section "override" toggle (on → this App overrides the realm; off → inherit).
// Numbers are kept as strings (empty = inherit that field).
//
// Origin has NO toggle: the section is a single value, so a toggle would say exactly
// what an empty field already says — and two controls for one fact can contradict each
// other (ticked but empty). The subdomain IS the switch: a value routes the host, empty
// drops the route.
const f = reactive({
  origin: { subdomain: '' },
  branding: {
    override: false, productName: '', primaryColor: '',
    logoAssetId: null as string | null, logoUrl: null as string | null,
    faviconAssetId: null as string | null, faviconUrl: null as string | null,
  },
  pageTheme: {
    override: false,
    accentColor: '', errorColor: '',
    buttonRadius: '', inputRadius: '', cardRadius: '',
    bodyFontFamily: '', titleFontFamily: '',
  },
  emailBranding: { override: false, productName: '', subjectPrefix: '', preheader: '', footerText: '', fromName: '', fromAddress: '', replyTo: '' },
  loginExperience: { override: false, internal: true, magicLink: true, providerIds: [] as string[] },
  // No override toggle: the realm has no such setting, the checkbox is the switch.
  access: { requireAssignment: false },
  selfReg: {
    override: false,
    posture: '' as '' | 'Off' | 'JitOnOtp' | 'ExplicitEndpoint' | 'InviteCode',
    enabled: false,
    requireEmailVerification: true,
    requireAdminApproval: false,
    allowedEmailDomains: [] as string[],
    defaultGroupIds: [] as string[],
    termsOfServiceUrl: '',
    privacyPolicyUrl: '',
  },
  registrationFields: {
    override: false,
    username: '' as '' | 'Off' | 'Optional' | 'Required',
    firstname: '' as '' | 'Off' | 'Optional' | 'Required',
    lastname: '' as '' | 'Off' | 'Optional' | 'Required',
  },
  // Sparse per field: `values` holds only what this App pins; everything else shows (and
  // sends) the realm's value. The same override toggle as every other section.
  signIn: {
    override: false,
    values: {} as Partial<SignInPolicyDto>,
    passkeyRpId: '',
    relatedOrigins: false,
    appOrigins: '',
  },
  clientSessions: { override: false, idle: '', absolute: '' },
  nativeGrants: { override: false, enabled: false, access: '', recentSignIn: false },
  rateLimits: {
    override: false,
    overrides: emptyRateLimitOverrides() as RateLimitOverrides,
    allowlistOverride: false,
    allowlist: [] as string[],
    mode: 'inherit' as 'inherit' | RateLimitEnforcementMode,
  },
  dcr: {
    override: false, enabled: false, access: '', refresh: '',
    reservedNames: [] as string[], perIp: '', perRealm: '',
  },
  cimd: { override: false, enabled: false, access: '', refresh: '' },
  // ChangeFeed has no override toggle either: "Enabled" already IS the switch — a stored
  // section with Enabled=false and no section at all mean the same thing to the reader
  // (AppChangeFeedSubscription falls back to ApplicationChangeFeedSettings.Disabled).
  // `configured` is not a control, it remembers whether this App already HAS a section, so
  // switching the feed off keeps the retention numbers instead of silently dropping them.
  changeFeed: {
    enabled: false,
    configured: false,
    retentionAgeDays: 7 as number | null,
    minimumEventCount: 1000 as number | null,
  },
})

const postureOptions = [
  { value: '', label: t('admin.appSettings.inherit', {}, '(inherit from realm)') },
  { value: 'Off', label: t('admin.appSettings.posture.off', {}, 'Off — no self-registration') },
  { value: 'JitOnOtp', label: t('admin.appSettings.posture.jit', {}, 'JIT-on-OTP (passwortlos)') },
  { value: 'ExplicitEndpoint', label: t('admin.appSettings.posture.explicit', {}, 'Expliziter Endpoint') },
  { value: 'InviteCode', label: t('admin.appSettings.posture.inviteCode', {}, 'Invite code (invite-only)') },
]

const requirementOptions = [
  { value: '', label: t('admin.appSettings.inherit', {}, '(inherit from realm)') },
  { value: 'Off', label: t('admin.regFields.off', {}, 'Aus') },
  { value: 'Optional', label: t('admin.regFields.optional', {}, 'Optional') },
  { value: 'Required', label: t('admin.regFields.required', {}, 'Required') },
]

const signInLevelOptions = computed<Array<{ value: SignInLevel; label: string }>>(() => [
  { value: 'Single', label: t('admin.signIn.level.single', {}, 'Single factor — one proof is enough') },
  { value: 'Multi', label: t('admin.signIn.level.multi', {}, 'Multi-factor — two different proofs, or a passkey') },
])
const ownFactorOptions = computed<Array<{ value: OwnFactorNotOffered; label: string }>>(() => [
  { value: 'Ignore', label: t('admin.signIn.ownFactor.ignore', {}, 'Ignore — do not ask for it') },
  { value: 'RequireViaBrowser', label: t('admin.signIn.ownFactor.requireViaBrowser', {}, 'Require it via the browser') },
])

function numStr(n?: number | null): string {
  return n === null || n === undefined ? '' : String(n)
}
function parseNum(s: string): number | null {
  const v = s.trim()
  if (v === '') return null
  const n = Number(v)
  return Number.isFinite(n) ? n : null
}

// Realm defaults — the value each section inherits when it is NOT overridden.
// Shown greyed in the (always-visible) fields so a setting stays findable and its
// effective value is visible without ticking "override" first (Modal & Form Contract R1).
const realmSettingsStore = useRealmSettingsStore()
// ADR 0019 — the App editor inherits the realm's EFFECTIVE limits.
const realmRateLimitBaseline = computed(() => realmSettingsStore.settings?.AuthRateLimits?.Policies ?? {})
const appRateLimitModeOptions = computed(() => [
  { value: 'inherit', label: t('admin.rateLimits.mode.inherit', {}, 'Inherit from realm') },
  { value: 'Enforce', label: t('admin.rateLimits.mode.enforce', {}, 'Enforce') },
  { value: 'LogOnly', label: t('admin.rateLimits.mode.logOnly', {}, 'Log only (evaluate and count, never reject)') },
])
// The realm's sign-in policy in force: saved, or derived from the deployment while unsaved.
const realmSignIn = computed<SignInPolicyDto>(() => realmSettingsStore.settings?.SignIn ?? realmSettingsStore.settings?.SignInInForce ?? SIGN_IN_POLICY_DEFAULTS)
const realmSignInConfigured = computed(() => !!realmSettingsStore.settings?.SignIn)
// ADR 0025 amendment A — an App can only raise the realm's floor. What this override sets
// below it: the backend refuses to save it, and a stored one runs under the floor.
const signInBelowFloor = computed<string[]>(() => {
  if (!f.signIn.override) return []
  const v = f.signIn.values
  const r = realmSignIn.value
  const below: string[] = []
  if (v.MinimumLevel === 'Single' && r.MinimumLevel === 'Multi')
    below.push(t('admin.signIn.minimumLevel', {}, 'Minimum level'))
  const methods: Array<[keyof SignInPolicyDto, string]> = [
    ['Password', t('admin.signIn.password', {}, 'Password')],
    ['EmailCode', t('admin.signIn.emailCode', {}, 'E-mail code')],
    ['Passkey', t('admin.signIn.passkey', {}, 'Passkey')],
    ['Totp', t('admin.signIn.totp', {}, 'Authenticator app (TOTP)')],
    ['EmailAfterPassword', t('admin.signIn.emailAfterPassword', {}, 'E-mail code after a password')],
  ]
  for (const [key, label] of methods)
    if (v[key] === true && r[key] === false) below.push(label)
  return below
})
const signInEffective = computed<SignInPolicyDto>(() => ({
  ...realmSignIn.value,
  ...(f.signIn.override ? f.signIn.values : {}),
}))

/** Binds one sign-in field: the App's pinned value, else the greyed realm value. Editing pins it. */
function signInBind(field: keyof SignInPolicyDto): any {
  return {
    modelValue: signInEffective.value[field],
    'onUpdate:modelValue': (v: unknown) => { (f.signIn.values as Record<string, unknown>)[field] = v },
    disabled: !f.signIn.override,
  }
}

const inh = computed(() => {
  const r = realmSettingsStore.settings
  return {
    branding: {
      productName: r?.Branding?.ProductName ?? '',
      primaryColor: r?.Branding?.PrimaryColor ?? '',
    },
    // Application-only by design: there is no realm theme to inherit. Empty
    // values leave the matching Cocoar UI token at its library default.
    pageTheme: {
      accentColor: '', errorColor: '',
      buttonRadius: '', inputRadius: '', cardRadius: '',
      bodyFontFamily: '', titleFontFamily: '',
    },
    emailBranding: {
      productName: r?.EmailBranding?.ProductName ?? r?.Branding?.ProductName ?? '',
      subjectPrefix: r?.EmailBranding?.SubjectPrefix ?? '',
      preheader: r?.EmailBranding?.Preheader ?? '',
      footerText: r?.EmailBranding?.FooterText ?? '',
      fromName: r?.EmailBranding?.FromName ?? '',
      fromAddress: r?.EmailBranding?.FromAddress ?? '',
      replyTo: r?.EmailBranding?.ReplyTo ?? '',
    },
    loginExperience: {
      internal: true,
      magicLink: appConfig.config.MagicLinkSelfService,
      providerIds: loginProviderOptions.value.map((p) => p.value),
    },
    selfReg: {
      posture: '',
      enabled: r?.SelfRegistration?.Enabled ?? false,
      requireEmailVerification: r?.SelfRegistration?.RequireEmailVerification ?? false,
      requireAdminApproval: r?.SelfRegistration?.RequireAdminApproval ?? false,
      allowedEmailDomains: r?.SelfRegistration?.AllowedEmailDomains ?? [],
      defaultGroupIds: r?.SelfRegistration?.DefaultGroupIds ?? [],
      termsOfServiceUrl: r?.SelfRegistration?.TermsOfServiceUrl ?? '',
      privacyPolicyUrl: r?.SelfRegistration?.PrivacyPolicyUrl ?? '',
    },
    registrationFields: {
      username: r?.RegistrationFields?.Username ?? '',
      firstname: r?.RegistrationFields?.Firstname ?? '',
      lastname: r?.RegistrationFields?.Lastname ?? '',
    },
    clientSessions: {
      idle: numStr(r?.ClientSessions?.IdleLifetimeDays),
      absolute: numStr(r?.ClientSessions?.AbsoluteLifetimeDays),
    },
    nativeGrants: {
      enabled: r?.NativeGrants?.Enabled ?? false,
      access: numStr(r?.NativeGrants?.AccessTokenLifetimeMinutes),
      recentSignIn: r?.NativeGrants?.RequireRecentSignInForPasskeyChanges ?? false,
    },
    dcr: {
      enabled: r?.Dcr?.Enabled ?? false,
      access: numStr(r?.Dcr?.AccessTokenLifetimeMinutes),
      refresh: numStr(r?.Dcr?.RefreshTokenLifetimeDays),
      reservedNames: r?.Dcr?.ReservedNames ?? [],
      perIp: numStr(r?.Dcr?.PerIpRateLimitPerHour),
      perRealm: numStr(r?.Dcr?.PerRealmRateLimitPerDay),
    },
    cimd: {
      enabled: r?.Cimd?.Enabled ?? false,
      access: numStr(r?.Cimd?.AccessTokenLifetimeMinutes),
      refresh: numStr(r?.Cimd?.RefreshTokenLifetimeDays),
    },
  } as Record<string, Record<string, unknown>>
})

// Binds one field: shows the staged override value when the section overrides,
// otherwise the greyed realm default. Disabled (and left at the inherited display)
// until the section's "override" toggle is on.
// Returns `any` so the v-bind spread satisfies each component's differently-typed
// modelValue (string / boolean / string[]) without per-field casts.
function fieldBind(section: string, field: string): any {
  const s = (f as Record<string, Record<string, unknown>>)[section]!
  const realmVals = inh.value[section]!
  return {
    modelValue: s.override ? s[field] : realmVals[field],
    'onUpdate:modelValue': (v: unknown) => { s[field] = v },
    disabled: !s.override,
  }
}

function resetForm() {
  f.origin.subdomain = ''
  f.branding.override = false; f.branding.productName = ''; f.branding.primaryColor = ''
  f.branding.logoAssetId = null; f.branding.faviconAssetId = null
  f.branding.logoUrl = null; f.branding.faviconUrl = null
  f.pageTheme.override = false; f.pageTheme.accentColor = ''; f.pageTheme.errorColor = ''
  f.pageTheme.buttonRadius = ''; f.pageTheme.inputRadius = ''; f.pageTheme.cardRadius = ''
  f.pageTheme.bodyFontFamily = ''; f.pageTheme.titleFontFamily = ''
  f.emailBranding.override = false; f.emailBranding.productName = ''
  f.emailBranding.subjectPrefix = ''; f.emailBranding.preheader = ''; f.emailBranding.footerText = ''
  f.emailBranding.fromName = ''; f.emailBranding.fromAddress = ''; f.emailBranding.replyTo = ''
  f.loginExperience.override = false; f.loginExperience.internal = true
  f.loginExperience.magicLink = true; f.loginExperience.providerIds = []
  f.access.requireAssignment = false
  f.selfReg.override = false; f.selfReg.posture = ''; f.selfReg.enabled = false
  f.selfReg.requireEmailVerification = true; f.selfReg.requireAdminApproval = false
  f.selfReg.allowedEmailDomains = []; f.selfReg.defaultGroupIds = []
  f.selfReg.termsOfServiceUrl = ''; f.selfReg.privacyPolicyUrl = ''
  f.registrationFields.override = false; f.registrationFields.username = ''
  f.registrationFields.firstname = ''; f.registrationFields.lastname = ''
  f.signIn.override = false; f.signIn.values = {}; f.signIn.passkeyRpId = ''; f.signIn.relatedOrigins = false; f.signIn.appOrigins = ''
  f.clientSessions.override = false; f.clientSessions.idle = ''; f.clientSessions.absolute = ''
  f.nativeGrants.override = false; f.nativeGrants.enabled = false; f.nativeGrants.access = ''; f.nativeGrants.recentSignIn = false
  f.rateLimits.override = false; f.rateLimits.overrides = emptyRateLimitOverrides()
  f.rateLimits.allowlistOverride = false; f.rateLimits.allowlist = []; f.rateLimits.mode = 'inherit'
  f.dcr.override = false; f.dcr.enabled = false; f.dcr.access = ''; f.dcr.refresh = ''
  f.dcr.reservedNames = []; f.dcr.perIp = ''; f.dcr.perRealm = ''
  f.cimd.override = false; f.cimd.enabled = false; f.cimd.access = ''; f.cimd.refresh = ''
  f.changeFeed.enabled = false; f.changeFeed.configured = false
  f.changeFeed.retentionAgeDays = 7; f.changeFeed.minimumEventCount = 1000
}

// F7-01 — the settings as loaded and the form right after loading: build() sends a field
// of an existing section back unchanged unless the admin changed it.
let loadedSettings: ApplicationSettingsDto | null = null
let loadedForm: typeof f | null = null

function populate(s?: ApplicationSettingsDto | null) {
  populateForm(s)
  loadedSettings = s ?? null
  loadedForm = JSON.parse(JSON.stringify(f))
}

function populateForm(s?: ApplicationSettingsDto | null) {
  resetForm()
  if (!s) return
  f.origin.subdomain = s.Origin?.Subdomain ?? ''
  if (s.Branding) {
    f.branding.override = true
    f.branding.productName = s.Branding.ProductName ?? ''
    f.branding.primaryColor = s.Branding.PrimaryColor ?? ''
    f.branding.logoAssetId = s.Branding.LogoAssetId ?? null
    f.branding.faviconAssetId = s.Branding.FaviconAssetId ?? null
    f.branding.logoUrl = s.Branding.LogoUrl ?? null
    f.branding.faviconUrl = s.Branding.FaviconUrl ?? null
  }
  if (s.PageTheme) {
    f.pageTheme.override = true
    f.pageTheme.accentColor = s.PageTheme.AccentColor ?? ''
    f.pageTheme.errorColor = s.PageTheme.ErrorColor ?? ''
    f.pageTheme.buttonRadius = numStr(s.PageTheme.ButtonRadiusPx)
    f.pageTheme.inputRadius = numStr(s.PageTheme.InputRadiusPx)
    f.pageTheme.cardRadius = numStr(s.PageTheme.CardRadiusPx)
    f.pageTheme.bodyFontFamily = s.PageTheme.BodyFontFamily ?? ''
    f.pageTheme.titleFontFamily = s.PageTheme.TitleFontFamily ?? ''
  }
  if (s.EmailBranding) {
    f.emailBranding.override = true
    f.emailBranding.productName = s.EmailBranding.ProductName ?? ''
    f.emailBranding.subjectPrefix = s.EmailBranding.SubjectPrefix ?? ''
    f.emailBranding.preheader = s.EmailBranding.Preheader ?? ''
    f.emailBranding.footerText = s.EmailBranding.FooterText ?? ''
    f.emailBranding.fromName = s.EmailBranding.FromName ?? ''
    f.emailBranding.fromAddress = s.EmailBranding.FromAddress ?? ''
    f.emailBranding.replyTo = s.EmailBranding.ReplyTo ?? ''
  }
  if (s.LoginExperience) {
    f.loginExperience.override = true
    f.loginExperience.internal = s.LoginExperience.InternalLoginEnabled ?? true
    f.loginExperience.magicLink = s.LoginExperience.MagicLinkEnabled ?? true
    f.loginExperience.providerIds = s.LoginExperience.LoginProviderIds ?? []
  }
  if (s.SelfRegistration) {
    const sr = s.SelfRegistration
    f.selfReg.override = true
    f.selfReg.posture = (sr.Posture as typeof f.selfReg.posture) ?? ''
    f.selfReg.enabled = sr.Enabled ?? false
    f.selfReg.requireEmailVerification = sr.RequireEmailVerification ?? true
    f.selfReg.requireAdminApproval = sr.RequireAdminApproval ?? false
    f.selfReg.allowedEmailDomains = sr.AllowedEmailDomains ?? []
    f.selfReg.defaultGroupIds = sr.DefaultGroupIds ?? []
    f.selfReg.termsOfServiceUrl = sr.TermsOfServiceUrl ?? ''
    f.selfReg.privacyPolicyUrl = sr.PrivacyPolicyUrl ?? ''
  }
  if (s.RegistrationFields) {
    const rf = s.RegistrationFields
    f.registrationFields.override = true
    f.registrationFields.username = (rf.Username as typeof f.registrationFields.username) ?? ''
    f.registrationFields.firstname = (rf.Firstname as typeof f.registrationFields.firstname) ?? ''
    f.registrationFields.lastname = (rf.Lastname as typeof f.registrationFields.lastname) ?? ''
  }
  if (s.SignIn) {
    const si = s.SignIn
    f.signIn.override = true
    const pinned: Record<string, unknown> = {}
    if (si.MinimumLevel != null) pinned.MinimumLevel = si.MinimumLevel
    if (si.SetupGraceDays != null) pinned.SetupGraceDays = si.SetupGraceDays
    if (si.Password != null) pinned.Password = si.Password
    if (si.EmailCode != null) pinned.EmailCode = si.EmailCode
    if (si.Passkey != null) pinned.Passkey = si.Passkey
    if (si.Totp != null) pinned.Totp = si.Totp
    if (si.EmailAfterPassword != null) pinned.EmailAfterPassword = si.EmailAfterPassword
    if (si.OwnFactorNotOffered != null) pinned.OwnFactorNotOffered = si.OwnFactorNotOffered
    f.signIn.values = pinned as Partial<SignInPolicyDto>
    f.signIn.passkeyRpId = si.PasskeyRpId ?? ''
    f.signIn.relatedOrigins = si.PasskeyRelatedOrigins === true
    f.signIn.appOrigins = (si.PasskeyAppOrigins ?? []).join('\n')
  }
  if (s.NativeGrants) {
    f.nativeGrants.override = true
    f.nativeGrants.enabled = s.NativeGrants.Enabled ?? false
    f.nativeGrants.access = numStr(s.NativeGrants.AccessTokenLifetimeMinutes)
    f.nativeGrants.recentSignIn = s.NativeGrants.RequireRecentSignInForPasskeyChanges ?? false
  }
  if (s.AuthRateLimits) {
    f.rateLimits.override = true
    f.rateLimits.overrides = overridesFromUpdate(s.AuthRateLimits)
    f.rateLimits.allowlistOverride = s.AuthRateLimits.SourceAllowlist != null
    f.rateLimits.allowlist = [...(s.AuthRateLimits.SourceAllowlist ?? [])]
    f.rateLimits.mode = s.AuthRateLimits.Mode ?? 'inherit'
  }
  if (s.ClientSessions) {
    f.clientSessions.override = true
    f.clientSessions.idle = numStr(s.ClientSessions.IdleLifetimeDays)
    f.clientSessions.absolute = numStr(s.ClientSessions.AbsoluteLifetimeDays)
  }
  if (s.Dcr) {
    f.dcr.override = true
    f.dcr.enabled = s.Dcr.Enabled ?? false
    f.dcr.access = numStr(s.Dcr.AccessTokenLifetimeMinutes)
    f.dcr.refresh = numStr(s.Dcr.RefreshTokenLifetimeDays)
    f.dcr.reservedNames = s.Dcr.ReservedNames ?? []
    f.dcr.perIp = numStr(s.Dcr.PerIpRateLimitPerHour)
    f.dcr.perRealm = numStr(s.Dcr.PerRealmRateLimitPerDay)
  }
  if (s.Cimd) {
    f.cimd.override = true
    f.cimd.enabled = s.Cimd.Enabled ?? false
    f.cimd.access = numStr(s.Cimd.AccessTokenLifetimeMinutes)
    f.cimd.refresh = numStr(s.Cimd.RefreshTokenLifetimeDays)
  }
  f.access.requireAssignment = s.Access?.RequireAssignment ?? false
  if (s.ChangeFeed) {
    f.changeFeed.enabled = s.ChangeFeed.Enabled
    f.changeFeed.configured = true
    f.changeFeed.retentionAgeDays = s.ChangeFeed.MinimumRetentionAgeDays ?? 7
    f.changeFeed.minimumEventCount = s.ChangeFeed.MinimumEventCount ?? 1000
  }
}

const orderedLoginProviders = computed(() => f.loginExperience.providerIds.map((id) => ({
  id,
  label: loginProviderOptions.value.find((option) => option.value === id)?.label ?? id,
})))

function moveLoginProvider(index: number, delta: -1 | 1) {
  if (!f.loginExperience.override) return
  const target = index + delta
  if (target < 0 || target >= f.loginExperience.providerIds.length) return
  const reordered = [...f.loginExperience.providerIds]
  ;[reordered[index], reordered[target]] = [reordered[target]!, reordered[index]!]
  f.loginExperience.providerIds = reordered
}

async function pickBrandAsset(kind: 'logo' | 'favicon') {
  if (!f.branding.override) return
  const currentId = kind === 'logo' ? f.branding.logoAssetId : f.branding.faviconAssetId
  const picker = dialog.open<AssetDto>(AssetPicker, {
    title: kind === 'logo'
      ? t('admin.customization.branding.pickLogo', {}, 'Select logo')
      : t('admin.customization.branding.pickFavicon', {}, 'Select favicon'),
    size: 'l',
  }, { selectedId: currentId })
  const selected = await picker.result
  if (!selected) return
  if (kind === 'logo') {
    f.branding.logoAssetId = selected.Id
    f.branding.logoUrl = selected.Url
  } else {
    f.branding.faviconAssetId = selected.Id
    f.branding.faviconUrl = selected.Url
  }
}

function clearBrandAsset(kind: 'logo' | 'favicon') {
  if (kind === 'logo') {
    f.branding.logoAssetId = null
    f.branding.logoUrl = null
  } else {
    f.branding.faviconAssetId = null
    f.branding.faviconUrl = null
  }
}

const effectiveLogoUrl = computed(() => f.branding.override
  ? f.branding.logoUrl || realmSettingsStore.settings?.Branding?.LogoUrl || null
  : realmSettingsStore.settings?.Branding?.LogoUrl ?? null)
const effectiveFaviconUrl = computed(() => f.branding.override
  ? f.branding.faviconUrl || realmSettingsStore.settings?.Branding?.FaviconUrl || null
  : realmSettingsStore.settings?.Branding?.FaviconUrl ?? null)
const effectiveProductName = computed(() => f.branding.override
  ? f.branding.productName.trim() || realmSettingsStore.settings?.Branding?.ProductName || ''
  : realmSettingsStore.settings?.Branding?.ProductName ?? '')
const effectivePrimaryColor = computed(() => f.branding.override
  ? f.branding.primaryColor.trim() || realmSettingsStore.settings?.Branding?.PrimaryColor || ''
  : realmSettingsStore.settings?.Branding?.PrimaryColor ?? '')
// The email override section only counts while its toggle is on — with it off the
// app inherits, so the overlay carries nothing and the backend resolves realm values.
const emailPreviewOverlay = computed(() => ({
  productName: f.branding.override ? f.branding.productName : undefined,
  primaryColor: f.branding.override ? f.branding.primaryColor : undefined,
  logoUrl: f.branding.override ? (f.branding.logoUrl || undefined) : undefined,
  branding: f.emailBranding.override
    ? {
        productName: f.emailBranding.productName,
        subjectPrefix: f.emailBranding.subjectPrefix,
        preheader: f.emailBranding.preheader,
        footerText: f.emailBranding.footerText,
        fromName: f.emailBranding.fromName,
        fromAddress: f.emailBranding.fromAddress,
        replyTo: f.emailBranding.replyTo,
      }
    : null,
}))

/** Build the override DTO as the COMPLETE desired state (the App PUT is a replace):
 * an overridden section sends its values, a non-overridden section sends `null` so the
 * backend clears that override (→ inherit the realm). Origin always sends a
 * section so an emptied field explicitly removes any existing route. */
function build(): ApplicationSettingsDto {
  // keep(section, field, read, built): an untouched field of a section the App already had
  // goes back as loaded (null keeps inheriting); see appSettingsRoundTrip.ts.
  const keep = <T,>(section: keyof ApplicationSettingsDto, field: string, read: (form: typeof f) => unknown, built: T) =>
    keepUnchanged(loadedSettings?.[section] as object | null | undefined, field,
      loadedForm ? read(loadedForm) : undefined, read(f), built) as T
  // An emptied list in an existing section is an explicit empty list (F7-02), not inherit.
  const list = (section: keyof ApplicationSettingsDto, values: string[]) =>
    loadedSettings?.[section] ? values : (values.length ? values : null)
  return {
    Origin: { Subdomain: f.origin.subdomain.trim() || null },
    Branding: f.branding.override
      ? {
          ProductName: f.branding.productName.trim() || null,
          PrimaryColor: f.branding.primaryColor.trim() || null,
          LogoAssetId: f.branding.logoAssetId,
          FaviconAssetId: f.branding.faviconAssetId,
        }
      : null,
    PageTheme: f.pageTheme.override
      ? {
          AccentColor: f.pageTheme.accentColor.trim() || null,
          ErrorColor: f.pageTheme.errorColor.trim() || null,
          ButtonRadiusPx: parseNum(f.pageTheme.buttonRadius),
          InputRadiusPx: parseNum(f.pageTheme.inputRadius),
          CardRadiusPx: parseNum(f.pageTheme.cardRadius),
          BodyFontFamily: f.pageTheme.bodyFontFamily.trim() || null,
          TitleFontFamily: f.pageTheme.titleFontFamily.trim() || null,
        }
      : null,
    EmailBranding: f.emailBranding.override
      ? {
          ProductName: f.emailBranding.productName.trim() || null,
          SubjectPrefix: f.emailBranding.subjectPrefix.trim() || null,
          Preheader: f.emailBranding.preheader.trim() || null,
          FooterText: f.emailBranding.footerText.trim() || null,
          FromName: f.emailBranding.fromName.trim() || null,
          FromAddress: f.emailBranding.fromAddress.trim() || null,
          ReplyTo: f.emailBranding.replyTo.trim() || null,
        }
      : null,
    LoginExperience: f.loginExperience.override
      ? {
          InternalLoginEnabled: keep('LoginExperience', 'InternalLoginEnabled', (x) => x.loginExperience.internal, f.loginExperience.internal),
          MagicLinkEnabled: keep('LoginExperience', 'MagicLinkEnabled', (x) => x.loginExperience.magicLink, f.loginExperience.magicLink),
          LoginProviderIds: keep('LoginExperience', 'LoginProviderIds', (x) => x.loginExperience.providerIds, f.loginExperience.providerIds),
        }
      : null,
    SelfRegistration: f.selfReg.override
      ? {
          Posture: keep('SelfRegistration', 'Posture', (x) => x.selfReg.posture, f.selfReg.posture || null),
          Enabled: keep('SelfRegistration', 'Enabled', (x) => x.selfReg.enabled, f.selfReg.enabled),
          RequireEmailVerification: keep('SelfRegistration', 'RequireEmailVerification', (x) => x.selfReg.requireEmailVerification, f.selfReg.requireEmailVerification),
          RequireAdminApproval: keep('SelfRegistration', 'RequireAdminApproval', (x) => x.selfReg.requireAdminApproval, f.selfReg.requireAdminApproval),
          AllowedEmailDomains: keep('SelfRegistration', 'AllowedEmailDomains', (x) => x.selfReg.allowedEmailDomains, list('SelfRegistration', f.selfReg.allowedEmailDomains)),
          DefaultGroupIds: keep('SelfRegistration', 'DefaultGroupIds', (x) => x.selfReg.defaultGroupIds, list('SelfRegistration', f.selfReg.defaultGroupIds)),
          TermsOfServiceUrl: f.selfReg.termsOfServiceUrl.trim() || null,
          PrivacyPolicyUrl: f.selfReg.privacyPolicyUrl.trim() || null,
        }
      : null,
    RegistrationFields: f.registrationFields.override
      ? {
          Username: f.registrationFields.username || null,
          Firstname: f.registrationFields.firstname || null,
          Lastname: f.registrationFields.lastname || null,
        }
      : null,
    SignIn: f.signIn.override
      ? {
          MinimumLevel: f.signIn.values.MinimumLevel ?? null,
          SetupGraceDays: f.signIn.values.SetupGraceDays ?? null,
          Password: f.signIn.values.Password ?? null,
          EmailCode: f.signIn.values.EmailCode ?? null,
          Passkey: f.signIn.values.Passkey ?? null,
          Totp: f.signIn.values.Totp ?? null,
          EmailAfterPassword: f.signIn.values.EmailAfterPassword ?? null,
          OwnFactorNotOffered: f.signIn.values.OwnFactorNotOffered ?? null,
          PasskeyRpId: f.signIn.passkeyRpId.trim() || null,
          PasskeyRelatedOrigins: f.signIn.passkeyRpId.trim() && f.signIn.relatedOrigins ? true : null,
          PasskeyAppOrigins: f.signIn.passkeyRpId.trim() && appOriginList.value.length
            ? appOriginList.value
            : null,
        }
      : null,
    NativeGrants: f.nativeGrants.override
      ? { Enabled: keep('NativeGrants', 'Enabled', (x) => x.nativeGrants.enabled, f.nativeGrants.enabled), AccessTokenLifetimeMinutes: parseNum(f.nativeGrants.access), RequireRecentSignInForPasskeyChanges: keep('NativeGrants', 'RequireRecentSignInForPasskeyChanges', (x) => x.nativeGrants.recentSignIn, f.nativeGrants.recentSignIn) }
      : null,
    AuthRateLimits: f.rateLimits.override
      ? {
          Policies: sparseRateLimitPolicies(f.rateLimits.overrides),
          SourceAllowlist: f.rateLimits.allowlistOverride ? [...f.rateLimits.allowlist] : undefined,
          Mode: f.rateLimits.mode === 'inherit' ? undefined : f.rateLimits.mode,
        }
      : null,
    ClientSessions: f.clientSessions.override
      ? { IdleLifetimeDays: parseNum(f.clientSessions.idle), AbsoluteLifetimeDays: parseNum(f.clientSessions.absolute) }
      : null,
    Dcr: f.dcr.override
      ? {
          Enabled: keep('Dcr', 'Enabled', (x) => x.dcr.enabled, f.dcr.enabled),
          AccessTokenLifetimeMinutes: parseNum(f.dcr.access),
          RefreshTokenLifetimeDays: parseNum(f.dcr.refresh),
          ReservedNames: keep('Dcr', 'ReservedNames', (x) => x.dcr.reservedNames, list('Dcr', f.dcr.reservedNames)),
          PerIpRateLimitPerHour: parseNum(f.dcr.perIp),
          PerRealmRateLimitPerDay: parseNum(f.dcr.perRealm),
        }
      : null,
    Cimd: f.cimd.override
      ? { Enabled: keep('Cimd', 'Enabled', (x) => x.cimd.enabled, f.cimd.enabled), AccessTokenLifetimeMinutes: parseNum(f.cimd.access), RefreshTokenLifetimeDays: parseNum(f.cimd.refresh) }
      : null,
    // Off and absent mean the same, so only the switched-on state is stored.
    Access: f.access.requireAssignment ? { RequireAssignment: true } : null,
    // An App that never had a change feed and is not getting one now sends NO section:
    // these settings are REPLACE, so emitting the defaults would materialize an override
    // that says exactly what no override already says — and show up in every draft plan as
    // a change nobody made. A section the App already has is kept (see `configured`).
    ChangeFeed: f.changeFeed.enabled || f.changeFeed.configured
      ? {
          Enabled: f.changeFeed.enabled,
          MinimumRetentionAgeDays: f.changeFeed.retentionAgeDays ?? 7,
          MinimumEventCount: f.changeFeed.minimumEventCount ?? 1000,
        }
      : null,
  }
}

// ── ADR 0027: which groups let their members into the app ──
const openingGroups = computed(() => groupStore.groups
  .filter((g) => !!props.applicationSlug && g.BoundTo.includes(props.applicationSlug)))
const allAppsGroups = computed(() => groupStore.groups
  .filter((g) => g.BoundTo.includes('*') && !openingGroups.value.includes(g)))
const groupNames = (groups: { Name: string }[]) => groups.map((g) => g.Name).sort().join(', ')

watch(() => props.modelValue, (s) => populate(s), { immediate: true })
onMounted(async () => {
  await Promise.all([groupStore.initialize(), loginProviderStore.loadAll()])
  groupOptions.value = groupStore.groups.map((g) => ({ value: g.Id, label: g.Name }))
  loginProviderOptions.value = loginProviderStore.providers
    .filter((p) => !p.IsBuiltIn && p.Enabled && (p.Type === 'Oidc' || p.Type === 'Saml'))
    .map((p) => ({ value: p.Id, label: p.DisplayName }))
  if (!realmSettingsStore.loaded) await realmSettingsStore.load()
})

defineExpose({ build })

// ── ADR 0025 §9: settings that only take effect through the App's own domain ──
// Classified by reading every reader of the setting: one that resolves the App from the
// client (a client bound to this App) or from the sign-in target works from any host;
// one that resolves it from the Host alone (a request without a client_id, or
// GetApplicationId()) only works on the App's own domain. 'partial' = both kinds exist.
// Keep docs/admin/applications.md ("Which settings need the app's own domain") in step.
type DomainBinding = 'always' | 'partial' | 'host'
const DOMAIN_BINDING = {
  emailBranding: 'partial',   // native OTP / registration mails brand from the Host
  selfReg: 'partial',         // web sign-up resolves by client; native OTP posture by Host
  registrationFields: 'partial',
  nativeGrants: 'partial',    // token grants resolve by client; OTP request / register begin by Host
  rateLimits: 'partial',      // native OTP request / registration carry no client
  dcr: 'host',
  cimd: 'host',
} as const satisfies Record<string, DomainBinding>

const hasOwnDomain = computed(() => f.origin.subdomain.trim().length > 0)

// WebAuthn related origins: the file the app publishes on its RP ID, listing every
// origin the Modgud login page runs on for this app — the realm's DECLARED public
// origin (ADR 0023; the browser's address only while it is unknown) and the app's own
// subdomain when it has one. Only this installation is known here; the dialog says so.
const relatedOriginsUrl = computed(() => `https://${f.signIn.passkeyRpId.trim()}/.well-known/webauthn`)
const relatedOriginsJson = computed(() => {
  const origins = [appConfig.config.PublicOrigin ?? window.location.origin]
  const sub = f.origin.subdomain.trim()
  if (sub) origins.push(`https://${sub}`)
  return JSON.stringify({ origins: [...new Set(origins)] }, null, 2)
})
// Native apps without a web origin, one per line: the exact origin the app signs, or for
// Android the certificate fingerprint / hash, which the server normalises to
// android:apk-key-hash:<base64url>. The platform ties the app to the RP (Android: the RP's
// assetlinks.json before it lets the app use the RP ID.
const appOriginList = computed(() => f.signIn.appOrigins
  .split(/\r?\n/).map((line) => line.trim()).filter((line) => line.length > 0))
const assetLinksUrl = computed(() => `https://${f.signIn.passkeyRpId.trim()}/.well-known/assetlinks.json`)

function showRelatedOriginsFile() {
  dialog.open(WellKnownFileDialog, {
    title: t('admin.signIn.relatedOriginsFileTitle', {}, 'Related origins file'),
    size: 'm',
  }, {
    url: relatedOriginsUrl.value,
    description: t('admin.signIn.relatedOriginsFileIntro', {}, 'The app has to serve this file on its passkey domain, at this address:'),
    note: t('admin.signIn.relatedOriginsFileNote', {}, 'It lists the login addresses of this Modgud installation. If the app also signs in through another installation (e.g. a test server), add that installation\'s addresses to the same file.'),
    content: relatedOriginsJson.value,
  })
}

const domainBoundLabels: Record<keyof typeof DOMAIN_BINDING, () => string> = {
  emailBranding: () => t('admin.appSettings.hostBound.section.emailBranding', {}, 'E-mail branding'),
  selfReg: () => t('admin.appSettings.hostBound.section.selfReg', {}, 'Registration policy'),
  registrationFields: () => t('admin.appSettings.hostBound.section.registrationFields', {}, 'Required fields at registration'),
  nativeGrants: () => t('admin.appSettings.hostBound.section.nativeGrants', {}, 'Native grants'),
  rateLimits: () => t('admin.appSettings.hostBound.section.rateLimits', {}, 'Rate limits'),
  dcr: () => t('admin.appSettings.hostBound.section.dcr', {}, 'Dynamic Client Registration'),
  cimd: () => t('admin.appSettings.hostBound.section.cimd', {}, 'Client ID Metadata Documents'),
}
/** Configured (overridden) sections that currently lack the domain they depend on. */
const configuredWithoutDomain = computed(() => {
  if (hasOwnDomain.value) return { host: [] as string[], partial: [] as string[] }
  const out = { host: [] as string[], partial: [] as string[] }
  for (const key of Object.keys(DOMAIN_BINDING) as Array<keyof typeof DOMAIN_BINDING>) {
    if (!(f[key as keyof typeof f] as { override?: boolean }).override) continue
    out[DOMAIN_BINDING[key] === 'host' ? 'host' : 'partial'].push(domainBoundLabels[key]())
  }
  return out
})

// ── Application page selection (ADR-0013): pick a realm variant per slot ──
const PAGE_SLOT_META = [
  { slug: 'login', label: t('admin.customization.pages.login.title', {}, 'Login') },
  { slug: 'password-forgot', label: t('admin.customization.pages.passwordForgot.title', {}, 'Forgot password') },
  { slug: 'logout', label: t('admin.customization.pages.logout.title', {}, 'Logout') },
  { slug: 'consent', label: t('admin.customization.pages.consent.title', {}, 'Consent') },
]
const APP_BUILT_IN = '__builtin__'
const appSlots = reactive<Record<string, AppSlotDto>>({})
const pagesError = ref<string | null>(null)
const pagesBusy = ref(false)

function appSlotOf(slug: string): AppSlotDto {
  return appSlots[slug] ?? { Slug: slug, InheritActive: true, ActiveVariantId: null, AvailableVariants: [] }
}

function keepSettingsVersion<T>(write: () => Promise<T>): Promise<T> {
  return props.keepSettingsVersion ? props.keepSettingsVersion(write) as Promise<T> : write()
}

const appPagesApi = useAppPagesApi()

async function loadAppPages() {
  const { applicationId } = props
  if (!applicationId || !appConfig.config.Features.PageBuilder) return
  try {
    // Listing may store the settings document (slot migration), as setting the active page does.
    const { Slots } = await keepSettingsVersion(() => appPagesApi.listSlots(applicationId))
    const bySlug = new Map(Slots.map((s) => [s.Slug, s]))
    for (const m of PAGE_SLOT_META) {
      appSlots[m.slug] = bySlug.get(m.slug)
        ?? { Slug: m.slug, InheritActive: true, ActiveVariantId: null, AvailableVariants: [] }
    }
  } catch (e: any) { pagesError.value = e?.message ?? String(e) }
}

// Active dropdown value: 'inherit' | '__builtin__' | realm-variantId.
function appActiveValue(slot: AppSlotDto): string {
  if (slot.InheritActive) return 'inherit'
  return slot.ActiveVariantId ?? APP_BUILT_IN
}

function appActiveOptions(slot: AppSlotDto) {
  return [
    { value: 'inherit', label: t('admin.appSettings.pages.inheritRealm', {}, 'Inherit realm') },
    { value: APP_BUILT_IN, label: t('admin.customization.pages.builtin', {}, 'Built-in (default)') },
    ...slot.AvailableVariants.map((v) => ({ value: v.Id, label: v.Name })),
  ]
}

async function setAppActive(slug: string, value: string | null) {
  const { applicationId } = props
  if (!applicationId) return
  pagesBusy.value = true
  pagesError.value = null
  try {
    await keepSettingsVersion(() => {
      if (value === 'inherit' || value === null) return appPagesApi.setActive(applicationId, slug, true, null)
      if (value === APP_BUILT_IN) return appPagesApi.setActive(applicationId, slug, false, null)
      return appPagesApi.setActive(applicationId, slug, false, value)
    })
    await loadAppPages()
  } catch (e: any) { pagesError.value = e?.message ?? String(e) } finally { pagesBusy.value = false }
}

watch(() => [activeTab.value, props.applicationId] as const, ([tab]) => {
  if (tab === 'pages') loadAppPages()
})
</script>

<template>
  <div class="flex flex-col min-w-0 min-h-0 flex-1 gap-3">
    <CoarNotice
      v-if="configuredWithoutDomain.host.length || configuredWithoutDomain.partial.length"
      variant="warning">
      {{ t('admin.appSettings.hostBound.noDomain', {}, `This app has no own domain. Some of its settings only take effect for requests that arrive through the app's own domain (set one under Origin & Branding).`) }}
      <template #details>
        <div v-if="configuredWithoutDomain.host.length">
          {{ t('admin.appSettings.hostBound.noEffect', {}, 'Currently without effect:') }}
          {{ configuredWithoutDomain.host.join(', ') }}
        </div>
        <div v-if="configuredWithoutDomain.partial.length">
          {{ t('admin.appSettings.hostBound.partlyNoEffect', {}, 'Only partly effective:') }}
          {{ configuredWithoutDomain.partial.join(', ') }}
        </div>
      </template>
    </CoarNotice>
    <CoarTabGroup v-model="activeTab" class="tab-bar">
      <CoarTab id="origin">{{ t('admin.appSettings.tabs.origin', {}, 'Origin & Branding') }}</CoarTab>
      <CoarTab id="access">{{ t('admin.appSettings.tabs.access', {}, 'Access') }}</CoarTab>
      <CoarTab id="registration">{{ t('admin.appSettings.tabs.registration', {}, 'Registrierung') }}</CoarTab>
      <CoarTab id="signIn">{{ t('admin.appSettings.tabs.signIn', {}, 'Sign-in') }}</CoarTab>
      <CoarTab id="sessions">{{ t('admin.appSettings.tabs.sessions', {}, 'Sessions') }}</CoarTab>
      <CoarTab id="grants">{{ t('admin.appSettings.tabs.grants', {}, 'Native Grants') }}</CoarTab>
      <CoarTab id="rateLimits">{{ t('admin.appSettings.tabs.rateLimits', {}, 'Rate limits') }}</CoarTab>
      <CoarTab id="oauth">{{ t('admin.appSettings.tabs.oauth', {}, 'OAuth (DCR/CIMD)') }}</CoarTab>
      <CoarTab id="sync">{{ t('admin.appSettings.tabs.sync', {}, 'Sync') }}</CoarTab>
      <CoarTab v-if="appConfig.config.Features.PageBuilder" id="pages">
        {{ t('admin.appSettings.tabs.pages', {}, 'Pages') }}
      </CoarTab>
    </CoarTabGroup>

    <!-- Origin & Branding -->
    <div v-show="activeTab === 'origin'" class="tab-content">
      <!-- No override toggle: the value IS the switch (see the form state). -->
      <CoarFormField :label="t('admin.appSettings.origin.subdomain', {}, `Subdomain (child of the realm's primary domain)`)"
        :hint="t('admin.appSettings.origin.subdomainHint', {}, 'A value routes this host to the app. Empty = no own subdomain, the app is reached through the realm URL — clearing the field removes the existing route.')">
        <CoarTextInput v-model="f.origin.subdomain" clearable placeholder="acmelist.cocoar.app" />
      </CoarFormField>

      <CoarCheckbox v-model="f.branding.override" :label="t('admin.appSettings.branding.override', {}, 'Custom Branding (Login/SPA)')" />
      <CoarFormField :label="t('admin.appSettings.branding.productName', {}, 'Produktname')">
        <CoarTextInput v-bind="fieldBind('branding', 'productName')" clearable />
      </CoarFormField>
      <CoarFormField :label="t('admin.appSettings.branding.primaryColor', {}, 'Primary Color (CSS)')">
        <ColorField v-bind="fieldBind('branding', 'primaryColor')" placeholder="#1077be" />
      </CoarFormField>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.customization.branding.logo', {}, 'Logo')">
          <div class="flex items-center gap-2">
            <div class="flex h-12 w-12 shrink-0 items-center justify-center overflow-hidden rounded border border-surface-200 bg-surface-50">
              <img v-if="effectiveLogoUrl" :src="effectiveLogoUrl" alt="" class="max-h-full max-w-full object-contain" />
              <span v-else class="text-xs text-surface-400">—</span>
            </div>
            <CoarButton size="s" variant="ghost" :disabled="!f.branding.override" @click="pickBrandAsset('logo')">
              {{ t('admin.customization.branding.pick', {}, 'Browse…') }}
            </CoarButton>
            <CoarButton v-if="f.branding.override && f.branding.logoAssetId" size="s" variant="ghost" @click="clearBrandAsset('logo')">
              {{ t('common.clear', {}, 'Clear') }}
            </CoarButton>
          </div>
        </CoarFormField>
        <CoarFormField :label="t('admin.customization.branding.favicon', {}, 'Favicon')">
          <div class="flex items-center gap-2">
            <div class="flex h-12 w-12 shrink-0 items-center justify-center overflow-hidden rounded border border-surface-200 bg-surface-50">
              <img v-if="effectiveFaviconUrl" :src="effectiveFaviconUrl" alt="" class="max-h-full max-w-full object-contain" />
              <span v-else class="text-xs text-surface-400">—</span>
            </div>
            <CoarButton size="s" variant="ghost" :disabled="!f.branding.override" @click="pickBrandAsset('favicon')">
              {{ t('admin.customization.branding.pick', {}, 'Browse…') }}
            </CoarButton>
            <CoarButton v-if="f.branding.override && f.branding.faviconAssetId" size="s" variant="ghost" @click="clearBrandAsset('favicon')">
              {{ t('common.clear', {}, 'Clear') }}
            </CoarButton>
          </div>
        </CoarFormField>
      </div>

      <div v-if="appConfig.config.Features.PageBuilder" class="check-row">
        <CoarCheckbox
          v-model="f.pageTheme.override"
          :label="t('admin.appSettings.pageTheme.override', {}, 'Custom page theme')" />
        <InfoTip :text="t('admin.appSettings.pageTheme.scope', {}, 'These tokens apply only inside this application’s custom pages. Built-in pages and the Modgud administration UI are never affected.')" />
      </div>
      <template v-if="appConfig.config.Features.PageBuilder">
        <div class="grid grid-cols-2 gap-3">
          <CoarFormField :label="t('admin.appSettings.pageTheme.accentColor', {}, 'Accent color')">
            <ColorField v-bind="fieldBind('pageTheme', 'accentColor')" placeholder="#10b981" />
          </CoarFormField>
          <CoarFormField :label="t('admin.appSettings.pageTheme.errorColor', {}, 'Error color')">
            <ColorField v-bind="fieldBind('pageTheme', 'errorColor')" placeholder="#e5484d" />
          </CoarFormField>
        </div>
        <div class="grid grid-cols-3 gap-3">
          <CoarFormField :label="t('admin.appSettings.pageTheme.buttonRadius', {}, 'Button radius (px)')">
            <CoarTextInput v-bind="fieldBind('pageTheme', 'buttonRadius')" type="number" min="0" max="999" clearable />
          </CoarFormField>
          <CoarFormField :label="t('admin.appSettings.pageTheme.inputRadius', {}, 'Input radius (px)')">
            <CoarTextInput v-bind="fieldBind('pageTheme', 'inputRadius')" type="number" min="0" max="999" clearable />
          </CoarFormField>
          <CoarFormField :label="t('admin.appSettings.pageTheme.cardRadius', {}, 'Card radius (px)')">
            <CoarTextInput v-bind="fieldBind('pageTheme', 'cardRadius')" type="number" min="0" max="999" clearable />
          </CoarFormField>
        </div>
        <div class="grid grid-cols-2 gap-3">
          <CoarFormField :label="t('admin.appSettings.pageTheme.bodyFontFamily', {}, 'Body font family')">
            <CoarTextInput v-bind="fieldBind('pageTheme', 'bodyFontFamily')" placeholder="Instrument Sans Variable" clearable />
          </CoarFormField>
          <CoarFormField :label="t('admin.appSettings.pageTheme.titleFontFamily', {}, 'Title font family')">
            <CoarTextInput v-bind="fieldBind('pageTheme', 'titleFontFamily')" placeholder="Instrument Sans Variable" clearable />
          </CoarFormField>
        </div>
      </template>

      <div class="override-row">
        <CoarCheckbox v-model="f.emailBranding.override" :label="t('admin.appSettings.email.override', {}, 'Custom Email Branding')" />
        <DomainBoundBadge kind="partial" :ineffective="!hasOwnDomain && f.emailBranding.override" />
      </div>
      <CoarFormField :label="t('admin.appSettings.email.fromName', {}, 'Sender display name')">
        <CoarTextInput v-bind="fieldBind('emailBranding', 'fromName')" clearable />
      </CoarFormField>
      <!-- Both fields in this row carry a hint glyph so their labels and inputs sit level. -->
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField
          :label="t('admin.appSettings.email.fromAddress', {}, 'Sender address')"
          :hint="t('admin.appSettings.email.fromAddressHint', {}, 'The address mail is sent from. Empty = inherit. Make sure your mail provider allows sending from it (SPF/DKIM).')"
        >
          <CoarTextInput v-bind="fieldBind('emailBranding', 'fromAddress')" type="email" clearable placeholder="noreply@example.com" />
        </CoarFormField>
        <CoarFormField
          :label="t('admin.appSettings.email.replyTo', {}, 'Reply-to address')"
          :hint="t('admin.appSettings.email.replyToHint', {}, 'Where replies to outbound mail go. Empty = replies go to the sender address.')"
        >
          <CoarTextInput v-bind="fieldBind('emailBranding', 'replyTo')" type="email" clearable />
        </CoarFormField>
      </div>
      <CoarFormField :label="t('admin.appSettings.email.productName', {}, 'Produktname in E-Mails')">
        <CoarTextInput v-bind="fieldBind('emailBranding', 'productName')" clearable />
      </CoarFormField>
      <CoarFormField :label="t('admin.appSettings.email.subjectPrefix', {}, 'Subject prefix')">
        <CoarTextInput v-bind="fieldBind('emailBranding', 'subjectPrefix')" clearable placeholder="My App" />
      </CoarFormField>
      <CoarFormField :label="t('admin.appSettings.email.preheader', {}, 'Preheader text')">
        <CoarTextInput v-bind="fieldBind('emailBranding', 'preheader')" clearable />
      </CoarFormField>
      <CoarFormField :label="t('admin.appSettings.email.footer', {}, 'Footer text')">
        <CoarTextInput v-bind="fieldBind('emailBranding', 'footerText')" clearable />
      </CoarFormField>

      <CoarCheckbox v-model="f.loginExperience.override" :label="t('admin.appSettings.login.override', {}, 'Custom login methods')" />
      <CoarCheckbox v-bind="fieldBind('loginExperience', 'internal')" :label="t('admin.appSettings.login.internal', {}, 'Username/password and passkeys')" />
      <CoarCheckbox v-bind="fieldBind('loginExperience', 'magicLink')" :label="t('admin.appSettings.login.magicLink', {}, 'Magic-link sign-in')" />
      <CoarFormField
        :label="t('admin.appSettings.login.providers', {}, 'External identity providers (selection order = button order)')"
        :hint="t('admin.appSettings.login.providersHint', {}, 'An empty selection disables external sign-in for this application.')">
        <CoarMultiSelect v-bind="fieldBind('loginExperience', 'providerIds')" :options="loginProviderOptions" searchable clearable />
        <div v-if="orderedLoginProviders.length" class="provider-order">
          <div v-for="(provider, index) in orderedLoginProviders" :key="provider.id" class="provider-order-row">
            <span>{{ index + 1 }}. {{ provider.label }}</span>
            <span class="provider-order-actions">
              <CoarButton size="s" variant="ghost" :disabled="!f.loginExperience.override || index === 0" @click="moveLoginProvider(index, -1)">↑</CoarButton>
              <CoarButton size="s" variant="ghost" :disabled="!f.loginExperience.override || index === orderedLoginProviders.length - 1" @click="moveLoginProvider(index, 1)">↓</CoarButton>
            </span>
          </div>
        </div>
      </CoarFormField>
      <CoarNotice
        v-if="f.loginExperience.override && !f.loginExperience.internal && !f.loginExperience.magicLink && f.loginExperience.providerIds.length === 0"
        variant="warning">
        {{ t('admin.appSettings.login.noneWarning', {}, 'No sign-in method remains enabled for this application.') }}
      </CoarNotice>

      <div class="grid gap-3 lg:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
        <BrandingPreview
          :product-name="effectiveProductName"
          :logo-url="effectiveLogoUrl"
          :primary-color="effectivePrimaryColor" />
        <!-- Rendered as THIS app (realm + its override), overlaid with the unsaved form. -->
        <EmailPreview :overlay="emailPreviewOverlay" :application-id="applicationId ?? null" />
      </div>
    </div>

    <!-- Who may enter the app (ADR 0027) -->
    <div v-show="activeTab === 'access'" class="tab-content">
      <div class="check-row">
        <CoarCheckbox
          v-model="f.access.requireAssignment"
          :label="t('admin.appSettings.access.requireAssignment', {}, 'Only assigned users may sign in to this app')" />
        <InfoTip :text="t('admin.appSettings.access.hint', {}, 'Modgud issues tokens for this app only to users in a group that names it, directly or through nested groups. Everyone else sees “No access to this app”. Off: every user of the realm gets a token, and the app decides alone.')" />
      </div>
      <CoarNotice v-if="openingGroups.length" variant="info">
        {{ t('admin.appSettings.access.groups', { groups: groupNames(openingGroups) }, 'Groups that give access: {groups}') }}
      </CoarNotice>
      <CoarNotice v-else :variant="f.access.requireAssignment ? 'warning' : 'info'">
        {{ t('admin.appSettings.access.noGroups', {}, 'No group names this app yet. With the restriction on, nobody can sign in to it. Assign the app to a group under Groups.') }}
      </CoarNotice>
      <p v-if="allAppsGroups.length" class="text-sm text-surface-500">
        {{ t('admin.appSettings.access.allAppsGroups', { groups: groupNames(allAppsGroups) }, 'Groups for all apps (*) do not give access, only their roles apply: {groups}') }}
      </p>
      <p class="text-sm text-surface-500">
        {{ t('admin.appSettings.access.selfRegHint', {}, 'If people can register for this app themselves, choose one of the groups that give access as a default group under Registration.') }}
      </p>
    </div>

    <!-- Registration -->
    <div v-show="activeTab === 'registration'" class="tab-content">
      <div class="override-row">
        <CoarCheckbox v-model="f.selfReg.override" :label="t('admin.appSettings.selfReg.override', {}, 'Custom Registration Policy')" />
        <DomainBoundBadge kind="partial" :ineffective="!hasOwnDomain && f.selfReg.override" />
      </div>
      <CoarFormField :label="t('admin.appSettings.selfReg.posture', {}, 'Posture (passwortlose Registrierung)')">
        <CoarSelect v-bind="fieldBind('selfReg', 'posture')" :options="postureOptions" />
      </CoarFormField>

        <div v-if="f.selfReg.posture === 'InviteCode'"
          class="rounded border border-amber-300 bg-amber-50 dark:border-amber-700/50 dark:bg-amber-900/20 p-3 text-sm space-y-1">
          <p class="font-medium">{{ t('admin.appSettings.posture.inviteCode.title', {}, 'Invite-code posture: how to hand out codes') }}</p>
          <p>{{ t('admin.appSettings.posture.inviteCode.ui', {}, 'Works immediately: mint codes in the admin under “Invite Codes” (sidebar, OAuth & Federation) for this app — no further setup required.') }}</p>
          <p>{{ t('admin.appSettings.posture.inviteCode.m2m', {}, 'For automatic minting by the backend app (M2M): create an OAuth scope “invite:write” bound to this app (App-ID set), and give a ServiceAccount a credential carrying that scope. The app then calls POST /api/app/{appId}/invite-codes with its client_credentials token.') }}</p>
          <p class="text-gray-500">{{ t('admin.appSettings.posture.inviteCode.redeem', {}, 'Redemption: the code travels on the native sign-up request (InviteCode field); unknown emails become users only with a valid, unused code. Existing confirmed users sign in normally (the code is ignored).') }}</p>
        </div>
        <CoarCheckbox v-bind="fieldBind('selfReg', 'enabled')" :label="t('admin.appSettings.selfReg.enabled', {}, 'Self-registration active')" />
        <CoarCheckbox v-bind="fieldBind('selfReg', 'requireEmailVerification')" :label="t('admin.appSettings.selfReg.verify', {}, 'Email verification required')" />
        <CoarCheckbox v-bind="fieldBind('selfReg', 'requireAdminApproval')" :label="t('admin.appSettings.selfReg.approval', {}, 'Admin approval required')" />
        <CoarFormField :label="t('admin.appSettings.selfReg.domains', {}, 'Allowed email domains (empty = all)')">
          <EditableStringList v-bind="fieldBind('selfReg', 'allowedEmailDomains')" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.selfReg.defaultGroups', {}, 'Default Groups (auto-membership after verification)')">
          <CoarMultiSelect
            v-bind="fieldBind('selfReg', 'defaultGroupIds')"
            :options="groupOptions"
            searchable
            clearable
            :placeholder="t('admin.appSettings.selfReg.defaultGroups.placeholder', {}, 'Select groups…')" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.selfReg.tos', {}, 'AGB-URL')">
          <CoarTextInput v-bind="fieldBind('selfReg', 'termsOfServiceUrl')" clearable />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.selfReg.privacy', {}, 'Datenschutz-URL')">
          <CoarTextInput v-bind="fieldBind('selfReg', 'privacyPolicyUrl')" clearable />
        </CoarFormField>

      <div class="override-row">
        <CoarCheckbox v-model="f.registrationFields.override" :label="t('admin.appSettings.regFields.override', {}, 'Custom Required Fields at Registration')" />
        <DomainBoundBadge kind="partial" :ineffective="!hasOwnDomain && f.registrationFields.override" />
      </div>
      <CoarFormField :label="t('admin.regFields.username', {}, 'Benutzername')"
        :hint="t('admin.appSettings.regFields.hint', {}, 'Which identity fields are required at account creation. Email is always required. Native clients must collect required fields.')">
        <CoarSelect v-bind="fieldBind('registrationFields', 'username')" :options="requirementOptions" />
      </CoarFormField>
      <CoarFormField :label="t('admin.regFields.firstname', {}, 'Vorname')">
        <CoarSelect v-bind="fieldBind('registrationFields', 'firstname')" :options="requirementOptions" />
      </CoarFormField>
      <CoarFormField :label="t('admin.regFields.lastname', {}, 'Nachname')">
        <CoarSelect v-bind="fieldBind('registrationFields', 'lastname')" :options="requirementOptions" />
      </CoarFormField>
    </div>

    <!-- Sign-in policy (ADR 0025) -->
    <div v-show="activeTab === 'signIn'" class="tab-content">
      <CoarCheckbox v-model="f.signIn.override" :label="t('admin.appSettings.signIn.override', {}, 'Custom sign-in policy for this app')" />
      <p class="text-sm text-surface-500">
        {{ t('admin.appSettings.signIn.floorHint', {}, 'The realm\'s sign-in policy is the floor: everyone shares the profile, so an app can require more or offer fewer methods, never less.') }}
      </p>
      <CoarNotice v-if="signInBelowFloor.length" variant="warning">
        {{ t('admin.appSettings.signIn.belowFloor', { fields: signInBelowFloor.join(', ') }, 'Below the realm\'s policy: {fields}. This app runs under the realm\'s policy for these, and saving is refused. To allow it, change the realm\'s sign-in policy (Realm settings → Security).') }}
      </CoarNotice>
      <CoarNotice v-if="!realmSignInConfigured" variant="info">
        {{ t('admin.appSettings.signIn.realmUnconfigured', {}, 'The realm has not saved its sign-in policy yet. The values shown as inherited are the defaults in force.') }}
      </CoarNotice>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.signIn.minimumLevel', {}, 'Minimum level')"
          :hint="t('admin.signIn.minimumLevelHint', {}, 'The level a sign-in to an app must reach. Users without a second factor yet may sign in at single-factor during the setup grace period.')">
          <CoarSelect v-bind="signInBind('MinimumLevel')" :options="signInLevelOptions" />
        </CoarFormField>
        <CoarFormField :label="t('admin.signIn.setupGraceDays', {}, 'Setup grace (days, 0–365)')"
          :hint="t('admin.signIn.setupGraceDaysHint', {}, 'How long a user without a second factor may keep signing in to an app that requires multi-factor. 0 = set up immediately.')">
          <CoarTextInput
            :model-value="String(signInEffective.SetupGraceDays)"
            :disabled="!f.signIn.override"
            @update:model-value="(v: string) => (f.signIn.values.SetupGraceDays = Math.min(365, Math.max(0, parseInt(v) || 0)))" />
        </CoarFormField>
      </div>
      <div class="grid grid-cols-2 gap-3">
        <div class="rounded border border-surface-200 p-3">
          <h3 class="mb-3 text-sm font-semibold">{{ t('admin.signIn.methods', {}, 'Sign-in methods') }}</h3>
          <div class="flex flex-col gap-2">
            <CoarCheckbox v-bind="signInBind('Password')" :label="t('admin.signIn.password', {}, 'Password')" />
            <CoarCheckbox v-bind="signInBind('EmailCode')" :label="t('admin.signIn.emailCode', {}, 'E-mail code')" />
            <CoarCheckbox v-bind="signInBind('Passkey')" :label="t('admin.signIn.passkey', {}, 'Passkey')" />
          </div>
        </div>
        <div class="rounded border border-surface-200 p-3">
          <h3 class="mb-3 text-sm font-semibold">{{ t('admin.signIn.secondFactors', {}, 'Second factors') }}</h3>
          <div class="flex flex-col gap-2">
            <CoarCheckbox v-bind="signInBind('Totp')" :label="t('admin.signIn.totp', {}, 'Authenticator app (TOTP)')" />
            <CoarCheckbox v-bind="signInBind('EmailAfterPassword')" :label="t('admin.signIn.emailAfterPassword', {}, 'E-mail code after a password')" />
          </div>
        </div>
      </div>
      <CoarFormField :label="t('admin.signIn.ownFactorNotOffered', {}, `User's own second factor, not offered by an app`)"
        :hint="t('admin.signIn.ownFactorNotOfferedHint', {}, 'What happens when a user turned on a second factor (e.g. an authenticator app) that an app does not offer.')
          + (signInEffective.OwnFactorNotOffered === 'Ignore'
            ? ' ' + t('admin.signIn.ownFactorIgnoreNotice', {}, 'Users who set up their own second factor (e.g. an authenticator app) are not asked for it when signing in to this app, unless the app offers it.')
            : '')">
        <CoarSelect v-bind="signInBind('OwnFactorNotOffered')" :options="ownFactorOptions" />
      </CoarFormField>
      <CoarFormField :label="t('admin.signIn.passkeyRpId', {}, 'Passkey RP ID')"
        :hint="t('admin.signIn.passkeyRpIdHint', {}, `Domain passkeys of this app are bound to. Empty = the realm's domain. Native clients may override it per client.`)">
        <CoarTextInput v-model="f.signIn.passkeyRpId" :disabled="!f.signIn.override" clearable placeholder="app.example.com" />
      </CoarFormField>
      <div class="check-row">
        <CoarCheckbox v-model="f.signIn.relatedOrigins"
          :disabled="!f.signIn.override || !f.signIn.passkeyRpId.trim()"
          :label="t('admin.signIn.relatedOrigins', {}, 'Offer the app\'s passkeys on the Modgud login page (related origins)')" />
        <InfoTip :text="t('admin.signIn.relatedOriginsInfo', {}, 'Browsers that support related origins (Chrome, Edge, Safari) then offer the app\'s passkeys on the Modgud login page; others fall back to the realm\'s passkeys. The app has to publish a file on its passkey domain for this.')" />
        <CoarButton
          v-if="f.signIn.relatedOrigins && f.signIn.passkeyRpId.trim()"
          size="s" variant="ghost" @click="showRelatedOriginsFile">
          {{ t('admin.signIn.relatedOriginsShowFile', {}, 'Show file') }}
        </CoarButton>
      </div>
      <CoarFormField :label="t('admin.signIn.appOrigins', {}, 'Native app origins')"
        :hint="t('admin.signIn.appOriginsHint', {}, 'Native apps whose platform reports no web origin and that may use this app\'s passkeys, one per line: the exact origin the app signs (e.g. app://notes). For Android, the SHA-256 fingerprint of the signing certificate (as shown in the Play Console) or android:apk-key-hash:<hash>. iOS and macOS apps report https://<RP ID> and need no entry. Needs the passkey RP ID.')
          + (f.signIn.passkeyRpId.trim()
            ? ' ' + t('admin.signIn.appOriginsAndroidNotice', { url: assetLinksUrl }, 'Android only lets the app use the passkeys when {url} lists the app\'s package and certificate with the permission delegate_permission/common.get_login_creds.')
            : '')">
        <textarea
          v-model="f.signIn.appOrigins"
          class="app-origins"
          rows="3"
          spellcheck="false"
          :disabled="!f.signIn.override || !f.signIn.passkeyRpId.trim()"
          placeholder="37:12:A2:19:EC:6E:C8:11:…&#10;app://notes" />
      </CoarFormField>
    </div>

    <!-- Native app / OAuth client sessions -->
    <div v-show="activeTab === 'sessions'" class="tab-content">
      <div class="check-row">
        <CoarCheckbox
          v-model="f.clientSessions.override"
          :label="t('admin.appSettings.sessions.override', {}, 'Custom client-session policy')" />
        <InfoTip :text="t('admin.appSettings.sessions.hint', {}, 'Override the realm default for refresh-token-backed sessions in this app. Individual OAuth clients can override this again. Access-token lifetime is configured separately and remains short.')" />
      </div>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.appSettings.sessions.idle', {}, 'Idle lifetime (days, 1–3650)')">
          <CoarTextInput v-bind="fieldBind('clientSessions', 'idle')" clearable placeholder="30" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.sessions.absolute', {}, 'Absolute lifetime (days, 1–3650)')">
          <CoarTextInput v-bind="fieldBind('clientSessions', 'absolute')" clearable placeholder="365" />
        </CoarFormField>
      </div>
    </div>

    <!-- Native Grants -->
    <div v-show="activeTab === 'grants'" class="tab-content">
      <div class="override-row">
        <CoarCheckbox v-model="f.nativeGrants.override" :label="t('admin.appSettings.grants.override', {}, 'Custom Native Grant Settings')" />
        <DomainBoundBadge kind="partial" :ineffective="!hasOwnDomain && f.nativeGrants.override" />
      </div>
      <CoarCheckbox v-bind="fieldBind('nativeGrants', 'enabled')" :label="t('admin.appSettings.grants.enabled', {}, 'Native Grants active')" />
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.appSettings.access', {}, 'Access-Token (Min, 1–60)')">
          <CoarTextInput v-bind="fieldBind('nativeGrants', 'access')" clearable placeholder="15" />
        </CoarFormField>
      </div>
      <CoarCheckbox v-bind="fieldBind('nativeGrants', 'recentSignIn')" :label="t('admin.appSettings.grants.requireRecentSignIn', {}, 'Passkey changes require a recent sign-in (15 min)')" />
    </div>

    <!-- Rate limits (ADR 0019) -->
    <div v-show="activeTab === 'rateLimits'" class="tab-content">
      <div class="override-row">
        <CoarCheckbox v-model="f.rateLimits.override" :label="t('admin.appSettings.rateLimits.override', {}, 'Custom rate limits for this App')" />
        <DomainBoundBadge kind="partial" :ineffective="!hasOwnDomain && f.rateLimits.override" />
      </div>
      <p class="text-sm">{{ t('admin.appSettings.rateLimits.hint', {}, 'Only the cells you override win over the realm; everything else inherits. The allowlist and the enforcement mode replace the realm values when set.') }}</p>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.rateLimits.mode.label', {}, 'Enforcement')">
          <CoarSelect v-model="f.rateLimits.mode" :options="appRateLimitModeOptions" :disabled="!f.rateLimits.override" />
        </CoarFormField>
        <CoarCheckbox v-model="f.rateLimits.allowlistOverride" :disabled="!f.rateLimits.override"
          :label="t('admin.appSettings.rateLimits.allowlistOverride', {}, 'Own source allowlist (replaces the realm list)')" />
      </div>
      <EditableStringList
        v-if="f.rateLimits.override && f.rateLimits.allowlistOverride"
        v-model="f.rateLimits.allowlist"
        appearance="compact-grid"
        min-height="8rem"
        :header-label="t('admin.rateLimits.allowlist', {}, 'Source allowlist — addresses or CIDR ranges exempt from the Source ceilings only (Target, Client and App still apply)')" />
      <AuthRateLimitsEditor v-model="f.rateLimits.overrides" :baseline="realmRateLimitBaseline" :disabled="!f.rateLimits.override" />
    </div>

    <!-- OAuth (DCR / CIMD) -->
    <div v-show="activeTab === 'oauth'" class="tab-content">
      <div class="override-row">
        <CoarCheckbox v-model="f.dcr.override" :label="t('admin.appSettings.dcr.override', {}, 'Custom DCR Settings')" />
        <DomainBoundBadge kind="host" :ineffective="!hasOwnDomain && f.dcr.override" />
      </div>
      <CoarCheckbox v-bind="fieldBind('dcr', 'enabled')" :label="t('admin.appSettings.dcr.enabled', {}, 'Dynamic Client Registration active')" />
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.appSettings.access', {}, 'Access-Token (Min, 1–60)')">
          <CoarTextInput v-bind="fieldBind('dcr', 'access')" clearable placeholder="15" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.refresh', {}, 'Refresh-Token (Tage, 1–30)')">
          <CoarTextInput v-bind="fieldBind('dcr', 'refresh')" clearable placeholder="7" />
        </CoarFormField>
      </div>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.appSettings.dcr.perIp', {}, 'Rate-Limit pro IP / Stunde')">
          <CoarTextInput v-bind="fieldBind('dcr', 'perIp')" clearable placeholder="5" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.dcr.perRealm', {}, 'Rate-Limit pro Realm / Tag')">
          <CoarTextInput v-bind="fieldBind('dcr', 'perRealm')" clearable placeholder="100" />
        </CoarFormField>
      </div>
      <CoarFormField :label="t('admin.appSettings.dcr.reservedNames', {}, 'Reservierte Client-Namen (Blockliste)')">
        <EditableStringList v-bind="fieldBind('dcr', 'reservedNames')" />
      </CoarFormField>

      <div class="override-row">
        <CoarCheckbox v-model="f.cimd.override" :label="t('admin.appSettings.cimd.override', {}, 'Custom CIMD Settings')" />
        <DomainBoundBadge kind="host" :ineffective="!hasOwnDomain && f.cimd.override" />
      </div>
      <CoarCheckbox v-bind="fieldBind('cimd', 'enabled')" :label="t('admin.appSettings.cimd.enabled', {}, 'CIMD active')" />
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField :label="t('admin.appSettings.access', {}, 'Access-Token (Min, 1–60)')">
          <CoarTextInput v-bind="fieldBind('cimd', 'access')" clearable placeholder="15" />
        </CoarFormField>
        <CoarFormField :label="t('admin.appSettings.refresh', {}, 'Refresh-Token (Tage, 1–30)')">
          <CoarTextInput v-bind="fieldBind('cimd', 'refresh')" clearable placeholder="7" />
        </CoarFormField>
      </div>
    </div>

    <!-- Consumer change feed -->
    <div v-show="activeTab === 'sync'" class="tab-content">
      <div class="check-row">
        <CoarCheckbox
          v-model="f.changeFeed.enabled"
          :label="t('admin.appSettings.changeFeed.enabled', {}, 'Enable consumer change feed')" />
        <InfoTip :text="t('admin.appSettings.changeFeed.hint', {}, 'Authorized OAuth clients assigned to this application can take a full snapshot and then resume changes through SSE or the polling endpoint. The feed contains a short-lived integration projection, not raw event-store events.')" />
      </div>
      <div class="grid grid-cols-2 gap-3">
        <CoarFormField
          :label="t('admin.appSettings.changeFeed.retentionAge', {}, 'Minimum retention age (days)')"
          :hint="t('admin.appSettings.changeFeed.retentionAgeHint', {}, 'Keep all changes inside this age window.')">
          <CoarNumberInput
            v-model="f.changeFeed.retentionAgeDays"
            :min="1"
            :max="3650"
            :step="1"
            placeholder="7" />
        </CoarFormField>
        <CoarFormField
          :label="t('admin.appSettings.changeFeed.minimumEvents', {}, 'Minimum retained changes')"
          :hint="t('admin.appSettings.changeFeed.minimumEventsHint', {}, 'Also keep at least this many newest changes, even for quiet applications.')">
          <CoarNumberInput
            v-model="f.changeFeed.minimumEventCount"
            :min="1"
            :max="1000000"
            :step="1"
            placeholder="1000" />
        </CoarFormField>
      </div>
    </div>

    <!-- PageBuilder schemas live behind dedicated endpoints so regular settings
         saves cannot accidentally overwrite a large page tree. -->
    <div v-if="appConfig.config.Features.PageBuilder" v-show="activeTab === 'pages'" class="tab-content">
      <CoarNotice v-if="!applicationId" variant="info">
        {{ t('admin.appSettings.pages.saveFirst', {}, 'Save the application first, then you can give its authentication pages their own layout.') }}
      </CoarNotice>
      <template v-else>
        <p class="check-row text-sm text-surface-500">
          {{ t('admin.appSettings.pages.hintV3Short', {}, 'Pick which page variant this app uses per slot; inherit follows the realm.') }}
          <InfoTip :text="t('admin.appSettings.pages.hintV3', {}, 'Pick which authentication page this application uses. Inherit follows the realm; variants are authored in Platform → Pages.')" />
        </p>
        <CoarNotice v-if="pagesError" variant="error">{{ pagesError }}</CoarNotice>

        <CoarFormField v-for="m in PAGE_SLOT_META" :key="m.slug" :label="m.label">
          <CoarSelect
            :model-value="appActiveValue(appSlotOf(m.slug))"
            :options="appActiveOptions(appSlotOf(m.slug))"
            :disabled="pagesBusy"
            @update:model-value="(v: string | null) => setAppActive(m.slug, v)" />
        </CoarFormField>
      </template>
    </div>
  </div>
</template>

<style scoped>
.tab-bar { margin-bottom: 8px; }
.check-row { display: flex; align-items: center; flex-wrap: wrap; gap: 6px; margin: 0; }
.app-origins {
  width: 100%;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 0.8125rem;
  line-height: 1.4;
  padding: 0.5rem 0.625rem;
  border: 1px solid var(--coar-border-neutral, #d1d5db);
  border-radius: 0.375rem;
  background: var(--coar-background-neutral-primary, #fff);
  color: inherit;
  resize: vertical;
}
.override-row { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.tab-content { display: flex; flex-direction: column; gap: 12px; min-height: 0; }
.page-links { display: flex; flex-direction: column; gap: 8px; }
.page-link {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 12px;
  border: 1px solid var(--coar-border-neutral-secondary);
  border-radius: var(--coar-radius-m, 6px);
}
.page-link p {
  margin: 2px 0 0;
  color: var(--coar-text-neutral-secondary);
  font-size: 0.8rem;
}

.app-page-slots { display: flex; flex-direction: column; gap: 12px; }
.app-slot {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 12px;
  border: 1px solid var(--coar-border-neutral-secondary);
  border-radius: var(--coar-radius-m, 6px);
}
.app-slot-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 16px;
  flex-wrap: wrap;
}
.app-slot-active { display: flex; flex-direction: column; gap: 2px; min-width: 200px; }
.active-label {
  font-size: 0.7rem;
  text-transform: uppercase;
  letter-spacing: 0.03em;
  color: var(--coar-text-neutral-secondary);
}
.app-variants { display: flex; flex-direction: column; gap: 6px; }
.app-variant {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 6px 8px;
  border: 1px solid var(--coar-border-neutral-secondary);
  border-radius: 4px;
  background: var(--coar-background-neutral-primary);
}
.app-variant-active { border-color: var(--coar-text-accent-primary, #4f46e5); }
.app-variant-name { font-size: 0.85rem; font-weight: 500; }
.app-variant-actions { display: flex; gap: 4px; flex-shrink: 0; }
.provider-order { display: flex; flex-direction: column; gap: 4px; margin-top: 8px; }
.provider-order-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 4px 8px;
  border: 1px solid var(--coar-border-neutral-secondary);
  border-radius: 4px;
  font-size: 0.85rem;
}
.provider-order-actions { display: flex; gap: 2px; }
</style>
