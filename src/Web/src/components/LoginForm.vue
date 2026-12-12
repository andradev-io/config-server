<script setup lang="ts">
import { computed, ref } from 'vue'
import { useAuth } from '../auth/session'

defineProps<{ notice: string | null }>()

const { loginWithPassword } = useAuth()
const username = ref('')
const password = ref('')
const show = ref(false)
const busy = ref(false)
const error = ref<string | null>(null)
const canSubmit = computed(() => !!username.value.trim() && !!password.value && !busy.value)

async function submit() {
  if (!canSubmit.value) return
  busy.value = true
  error.value = null
  try {
    error.value = await loginWithPassword(username.value, password.value)
    if (!error.value) password.value = ''
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <v-card max-width="420" class="mx-auto">
    <v-form @submit.prevent="submit">
      <v-card-title>Sign in</v-card-title>
      <v-card-text>
        <v-alert v-if="notice && !error" type="warning" variant="tonal" density="compact" class="mb-3">{{ notice }}</v-alert>
        <v-alert v-if="error" type="error" variant="tonal" density="compact" class="mb-3">{{ error }}</v-alert>
        <v-text-field
          v-model="username"
          label="Username"
          autocomplete="username"
          autofocus
          class="mb-2"
        />
        <v-text-field
          v-model="password"
          label="Password"
          :type="show ? 'text' : 'password'"
          autocomplete="current-password"
          :append-inner-icon="show ? 'mdi-eye-off-outline' : 'mdi-eye-outline'"
          hide-details
          @click:append-inner="show = !show"
        />
      </v-card-text>
      <v-card-actions>
        <v-spacer />
        <v-btn type="submit" color="primary" variant="flat" prepend-icon="mdi-login" :loading="busy" :disabled="!canSubmit">
          Sign in
        </v-btn>
      </v-card-actions>
    </v-form>
  </v-card>
</template>
