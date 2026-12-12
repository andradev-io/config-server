<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import {
  createUser,
  deleteUser,
  listUsers,
  setUserPassword,
  updateUser,
  type LocalUser,
} from '../api/localAuth'
import { FilesApiError } from '../api/files'
import PageHeader from '../components/PageHeader.vue'
import { useAuth } from '../auth/session'
import { formatInstant } from '../utils/keys'

const MIN_PASSWORD = 10
const ROLE_SUGGESTIONS = ['config:read', 'config:write', 'config:admin']

const { state: auth } = useAuth()
const users = ref<LocalUser[]>([])
const loading = ref(false)
const error = ref<string | null>(null)
const search = ref('')
const snackbar = ref({ show: false, text: '' })
const notify = (text: string) => (snackbar.value = { show: true, text })
const messageOf = (e: unknown) => (e instanceof FilesApiError || e instanceof Error ? e.message : 'Unexpected error.')

const rows = computed(() => {
  const q = search.value.trim().toLowerCase()
  return q ? users.value.filter((u) => `${u.username} ${u.displayName ?? ''}`.toLowerCase().includes(q)) : users.value
})
const isSelf = (u: LocalUser) => u.username.toLowerCase() === (auth.me?.username ?? '').toLowerCase()

async function load() {
  loading.value = true
  error.value = null
  try {
    users.value = await listUsers()
  } catch (e) {
    error.value = messageOf(e)
    users.value = []
  } finally {
    loading.value = false
  }
}
onMounted(load)

// ---- create / edit
interface Form {
  username: string
  displayName: string
  password: string
  roles: string[]
}
const dialog = ref<{ show: boolean; editing: LocalUser | null; busy: boolean; error: string | null }>({
  show: false,
  editing: null,
  busy: false,
  error: null,
})
const form = ref<Form>({ username: '', displayName: '', password: '', roles: ['config:read'] })
const showPassword = ref(false)

const passwordError = computed(() =>
  form.value.password && form.value.password.length < MIN_PASSWORD ? `At least ${MIN_PASSWORD} characters.` : null,
)
const canSave = computed(() =>
  dialog.value.editing
    ? !dialog.value.busy
    : !!form.value.username.trim() && form.value.password.length >= MIN_PASSWORD && !dialog.value.busy,
)

function openCreate() {
  form.value = { username: '', displayName: '', password: '', roles: ['config:read'] }
  showPassword.value = false
  dialog.value = { show: true, editing: null, busy: false, error: null }
}
function openEdit(u: LocalUser) {
  form.value = { username: u.username, displayName: u.displayName ?? '', password: '', roles: [...u.roles] }
  dialog.value = { show: true, editing: u, busy: false, error: null }
}
async function save() {
  if (!canSave.value) return
  const d = dialog.value
  d.busy = true
  d.error = null
  try {
    if (d.editing) {
      await updateUser(d.editing.username, { displayName: form.value.displayName.trim(), roles: form.value.roles })
      notify(`Saved ${d.editing.username}`)
    } else {
      await createUser({
        username: form.value.username.trim(),
        password: form.value.password,
        displayName: form.value.displayName.trim() || undefined,
        roles: form.value.roles,
      })
      notify(`Created ${form.value.username.trim().toLowerCase()}`)
    }
    d.show = false
    void load()
  } catch (e) {
    d.error = messageOf(e)
  } finally {
    d.busy = false
  }
}

async function toggleDisabled(u: LocalUser) {
  try {
    await updateUser(u.username, { disabled: !u.disabled })
    notify(`${u.username} ${u.disabled ? 'enabled' : 'disabled'}`)
    void load()
  } catch (e) {
    notify(messageOf(e))
  }
}

// ---- reset password
const reset = ref<{ show: boolean; user: LocalUser | null; password: string; busy: boolean; error: string | null }>({
  show: false,
  user: null,
  password: '',
  busy: false,
  error: null,
})
const resetError = computed(() =>
  reset.value.password && reset.value.password.length < MIN_PASSWORD ? `At least ${MIN_PASSWORD} characters.` : null,
)
function openReset(u: LocalUser) {
  reset.value = { show: true, user: u, password: '', busy: false, error: null }
}
async function runReset() {
  const r = reset.value
  if (!r.user || r.password.length < MIN_PASSWORD || r.busy) return
  r.busy = true
  r.error = null
  try {
    await setUserPassword(r.user.username, r.password)
    r.show = false
    notify(`Password of ${r.user.username} changed`)
  } catch (e) {
    r.error = messageOf(e)
  } finally {
    r.busy = false
  }
}

// ---- delete
const del = ref<{ show: boolean; user: LocalUser | null; busy: boolean; error: string | null }>({
  show: false,
  user: null,
  busy: false,
  error: null,
})
async function runDelete() {
  const d = del.value
  if (!d.user || d.busy) return
  d.busy = true
  d.error = null
  try {
    await deleteUser(d.user.username)
    d.show = false
    notify(`Deleted ${d.user.username}`)
    void load()
  } catch (e) {
    d.error = messageOf(e)
  } finally {
    d.busy = false
  }
}
</script>

<template>
  <div class="users-view">
    <PageHeader
      title="Users"
      icon="mdi-account-multiple-outline"
      subtitle="People who can sign in to this server. Roles use the same format as everywhere else: config:read, config:write:billing-service, config:read:billing-service:prd. Changes apply on the user's next request."
    >
      <template #actions>
        <v-btn prepend-icon="mdi-refresh" :loading="loading" @click="load">Refresh</v-btn>
        <v-btn color="primary" variant="flat" prepend-icon="mdi-plus" @click="openCreate">New user</v-btn>
      </template>
    </PageHeader>

    <v-row dense class="mb-1">
      <v-col cols="12" sm="6" md="4">
        <v-text-field
          v-model="search"
          label="Filter by username or name"
          prepend-inner-icon="mdi-magnify"
          clearable
          density="comfortable"
          hide-details
          autocomplete="off"
        />
      </v-col>
    </v-row>

    <v-alert v-if="error" type="error" variant="tonal" class="mb-3">
      <div class="d-flex align-center ga-2">
        <span>{{ error }}</span>
        <v-spacer />
        <v-btn size="small" @click="load">Retry</v-btn>
      </div>
    </v-alert>
    <v-progress-linear v-if="loading" indeterminate class="mb-2" />
    <div v-if="!loading && !error && !rows.length" class="text-medium-emphasis pa-4 text-center">
      {{ users.length ? 'No users match the filter.' : 'No users yet.' }}
    </div>

    <v-card v-if="rows.length" class="table-scroll">
      <v-table density="comfortable">
        <thead>
          <tr>
            <th>Username</th>
            <th>Roles</th>
            <th>Status</th>
            <th>Last sign-in</th>
            <th>Created</th>
            <th />
          </tr>
        </thead>
        <tbody>
          <tr v-for="u in rows" :key="u.username">
            <td class="text-break">
              <div class="font-mono">{{ u.username }}<span v-if="isSelf(u)" class="text-caption text-medium-emphasis"> (you)</span></div>
              <div v-if="u.displayName" class="text-caption text-medium-emphasis">{{ u.displayName }}</div>
            </td>
            <td>
              <div class="d-flex flex-wrap ga-1">
                <v-chip v-for="r in u.roles" :key="r" size="x-small" label class="font-mono">{{ r }}</v-chip>
                <span v-if="!u.roles.length" class="text-medium-emphasis">no access</span>
              </div>
            </td>
            <td>
              <v-chip size="small" label :color="u.disabled ? undefined : 'neutral'">{{ u.disabled ? 'disabled' : 'active' }}</v-chip>
            </td>
            <td class="text-no-wrap">{{ formatInstant(u.lastLoginAt, 'never') }}</td>
            <td class="text-no-wrap">{{ formatInstant(u.createdAt) }}</td>
            <td class="text-no-wrap text-right">
              <v-btn icon="mdi-pencil-outline" size="small" variant="text" :aria-label="`Edit ${u.username}`" title="Edit" @click="openEdit(u)" />
              <v-btn icon="mdi-lock-reset" size="small" variant="text" :aria-label="`Set a new password for ${u.username}`" title="Set a new password" @click="openReset(u)" />
              <v-btn
                :icon="u.disabled ? 'mdi-account-check-outline' : 'mdi-account-cancel-outline'"
                size="small"
                variant="text"
                :aria-label="`${u.disabled ? 'Enable' : 'Disable'} ${u.username}`"
                :title="u.disabled ? 'Enable' : 'Disable'"
                @click="toggleDisabled(u)"
              />
              <v-btn
                icon="mdi-delete-outline"
                size="small"
                variant="text"
                color="error"
                :aria-label="`Delete ${u.username}`"
                title="Delete"
                @click="del = { show: true, user: u, busy: false, error: null }"
              />
            </td>
          </tr>
        </tbody>
      </v-table>
    </v-card>

    <!-- New / edit -->
    <v-dialog v-model="dialog.show" max-width="520" scrollable>
      <v-card :title="dialog.editing ? `Edit ${dialog.editing.username}` : 'New user'">
        <v-form @submit.prevent="save">
          <v-card-text>
            <v-text-field
              v-if="!dialog.editing"
              v-model="form.username"
              label="Username"
              autocomplete="off"
              autofocus
              hint="Lowercase letters, digits and . _ - @"
              persistent-hint
              class="mb-3"
            />
            <v-text-field v-model="form.displayName" label="Display name (optional)" autocomplete="off" class="mb-3" />
            <v-text-field
              v-if="!dialog.editing"
              v-model="form.password"
              label="Password"
              :type="showPassword ? 'text' : 'password'"
              autocomplete="new-password"
              :append-inner-icon="showPassword ? 'mdi-eye-off-outline' : 'mdi-eye-outline'"
              :error-messages="passwordError ?? undefined"
              :hint="`At least ${MIN_PASSWORD} characters. Share it with the user; they can change it after signing in.`"
              persistent-hint
              class="mb-3"
              @click:append-inner="showPassword = !showPassword"
            />
            <v-combobox
              v-model="form.roles"
              :items="ROLE_SUGGESTIONS"
              label="Roles"
              multiple
              chips
              closable-chips
              hint="Pick or type a role. Scope it with config:write:<app>[:<env>]. config:admin is global only."
              persistent-hint
            />
            <v-alert v-if="dialog.error" type="error" variant="tonal" density="compact" class="mt-3">{{ dialog.error }}</v-alert>
          </v-card-text>
          <v-card-actions>
            <v-spacer />
            <v-btn :disabled="dialog.busy" @click="dialog.show = false">Cancel</v-btn>
            <v-btn type="submit" color="primary" variant="flat" :loading="dialog.busy" :disabled="!canSave">
              {{ dialog.editing ? 'Save' : 'Create' }}
            </v-btn>
          </v-card-actions>
        </v-form>
      </v-card>
    </v-dialog>

    <!-- Set password -->
    <v-dialog v-model="reset.show" max-width="440">
      <v-card :title="`New password for ${reset.user?.username ?? ''}`">
        <v-form @submit.prevent="runReset">
          <v-card-text>
            <v-text-field
              v-model="reset.password"
              label="New password"
              type="password"
              autocomplete="new-password"
              autofocus
              :error-messages="resetError ?? undefined"
              :hint="`At least ${MIN_PASSWORD} characters.`"
              persistent-hint
            />
            <v-alert v-if="reset.error" type="error" variant="tonal" density="compact" class="mt-3">{{ reset.error }}</v-alert>
          </v-card-text>
          <v-card-actions>
            <v-spacer />
            <v-btn :disabled="reset.busy" @click="reset.show = false">Cancel</v-btn>
            <v-btn type="submit" color="primary" variant="flat" :loading="reset.busy" :disabled="reset.password.length < MIN_PASSWORD">
              Set password
            </v-btn>
          </v-card-actions>
        </v-form>
      </v-card>
    </v-dialog>

    <!-- Delete -->
    <v-dialog v-model="del.show" max-width="440">
      <v-card title="Delete user">
        <v-card-text>
          Delete <strong>{{ del.user?.username }}</strong>? They are signed out at once and cannot sign in again. This cannot be undone.
          <v-alert v-if="del.error" type="error" variant="tonal" density="compact" class="mt-3">{{ del.error }}</v-alert>
        </v-card-text>
        <v-card-actions>
          <v-spacer />
          <v-btn :disabled="del.busy" @click="del.show = false">Cancel</v-btn>
          <v-btn color="error" variant="flat" :loading="del.busy" @click="runDelete">Delete</v-btn>
        </v-card-actions>
      </v-card>
    </v-dialog>

    <v-snackbar v-model="snackbar.show" timeout="2500">{{ snackbar.text }}</v-snackbar>
  </div>
</template>

<style scoped>
.users-view {
  min-width: 0;
}
.table-scroll {
  overflow-x: auto;
}
</style>
