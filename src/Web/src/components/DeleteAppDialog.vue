<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { deleteApp } from '../api/apps'
import { FilesApiError } from '../api/files'
import { appDialogs } from '../composables/useAppDialogs'
import { useContext } from '../composables/useContext'
import { alertType } from '../utils/alerts'

const ctx = useContext()
const typed = ref('')
const busy = ref(false)
const error = ref<{ kind: string; message: string } | null>(null)

const open = computed({
  get: () => appDialogs.remove !== null,
  set: (v: boolean) => {
    if (!v) appDialogs.remove = null
  },
})
watch(
  () => appDialogs.remove,
  (app) => {
    if (app === null) return
    typed.value = ''
    busy.value = false
    error.value = null
  },
)

async function submit() {
  const app = appDialogs.remove
  if (app === null || typed.value !== app || busy.value) return
  busy.value = true
  error.value = null
  try {
    await deleteApp(app)
    appDialogs.remove = null
    // The application is gone: leave it without asking about unsaved edits to its files.
    // No unsaved-edits question: the application is gone.
    ctx.forgetApp(app)
    await ctx.refresh()
  } catch (e) {
    error.value =
      e instanceof FilesApiError ? { kind: e.kind, message: e.message } : { kind: 'network', message: 'Unexpected error.' }
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <v-dialog v-model="open" max-width="480">
    <v-card title="Delete application">
      <v-card-text>
        <p class="mb-3">
          This permanently deletes every file of <strong class="font-mono">{{ appDialogs.remove }}</strong>: the default
          configuration, all environment overrides and the declared variables. Unsaved edits to it are lost.
        </p>
        <p class="mb-3 text-medium-emphasis">
          API keys and identity provider roles that name it are not removed: revoke them separately.
        </p>
        <v-text-field
          v-model="typed"
          :label="`Type ${appDialogs.remove} to confirm`"
          autocomplete="off"
          autofocus
          hide-details
          class="font-mono"
          @keydown.enter="submit"
        />
        <v-alert v-if="error" :type="alertType(error.kind)" variant="tonal" class="mt-3">{{ error.message }}</v-alert>
      </v-card-text>
      <v-card-actions>
        <v-spacer />
        <v-btn @click="open = false">Cancel</v-btn>
        <v-btn color="error" variant="flat" :disabled="typed !== appDialogs.remove" :loading="busy" @click="submit">
          Delete
        </v-btn>
      </v-card-actions>
    </v-card>
  </v-dialog>
</template>
