<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useAuth } from '../auth/session'

const open = defineModel<boolean>({ required: true })
const emit = defineEmits<{ changed: [] }>()

const MIN_LENGTH = 10
const { changeOwnPassword } = useAuth()
const current = ref('')
const next = ref('')
const repeat = ref('')
const busy = ref(false)
const error = ref<string | null>(null)

watch(open, (o) => {
  if (o) {
    current.value = next.value = repeat.value = ''
    error.value = null
  }
})

const nextError = computed(() =>
  next.value && next.value.length < MIN_LENGTH ? `At least ${MIN_LENGTH} characters.` : null,
)
const repeatError = computed(() => (repeat.value && repeat.value !== next.value ? 'Does not match.' : null))
const canSave = computed(
  () => !!current.value && next.value.length >= MIN_LENGTH && next.value === repeat.value && !busy.value,
)

async function save() {
  if (!canSave.value) return
  busy.value = true
  error.value = null
  try {
    await changeOwnPassword(current.value, next.value)
    open.value = false
    emit('changed')
  } catch (e) {
    error.value = e instanceof Error ? e.message : 'Could not change the password.'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <v-dialog v-model="open" max-width="440">
    <v-card title="Change password">
      <v-form @submit.prevent="save">
        <v-card-text>
          <v-text-field
            v-model="current"
            label="Current password"
            type="password"
            autocomplete="current-password"
            autofocus
            class="mb-2"
          />
          <v-text-field
            v-model="next"
            label="New password"
            type="password"
            autocomplete="new-password"
            :error-messages="nextError ?? undefined"
            :hint="`At least ${MIN_LENGTH} characters.`"
            persistent-hint
            class="mb-2"
          />
          <v-text-field
            v-model="repeat"
            label="Repeat the new password"
            type="password"
            autocomplete="new-password"
            :error-messages="repeatError ?? undefined"
          />
          <v-alert v-if="error" type="error" variant="tonal" density="compact" class="mt-2">{{ error }}</v-alert>
        </v-card-text>
        <v-card-actions>
          <v-spacer />
          <v-btn :disabled="busy" @click="open = false">Cancel</v-btn>
          <v-btn type="submit" color="primary" variant="flat" :loading="busy" :disabled="!canSave">Change password</v-btn>
        </v-card-actions>
      </v-form>
    </v-card>
  </v-dialog>
</template>
