<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { createApp } from '../api/apps'
import { FilesApiError } from '../api/files'
import { useAuth } from '../auth/session'
import { appDialogs } from '../composables/useAppDialogs'
import { useContext } from '../composables/useContext'
import { alertType } from '../utils/alerts'
import { APP_NAME_HINT, validateEnvironmentNames, validateNewAppName } from '../utils/apps'
import { emptyTemplate, type FileFormat } from '../utils/fileNames'

type Start = 'empty' | 'paste' | 'copy'

const ctx = useContext()
const { grants } = useAuth()
const formats = [
  { title: 'JSON', value: 'json' },
  { title: 'YAML', value: 'yaml' },
  { title: '.env', value: 'env' },
]

const name = ref('')
const format = ref<FileFormat>('json')
const start = ref<Start>('empty')
const content = ref('')
const copyFrom = ref<string | null>(null)
const environments = ref<string[]>([])
const busy = ref(false)
const error = ref<{ kind: string; message: string } | null>(null)

watch(
  () => appDialogs.create,
  (open) => {
    if (!open) return
    name.value = ''
    format.value = 'json'
    start.value = 'empty'
    content.value = ''
    copyFrom.value = ctx.state.app
    environments.value = ctx.state.environments.map((e) => e.name)
    busy.value = false
    error.value = null
  },
)

const nameError = computed(() => validateNewAppName(name.value.trim(), ctx.state.apps, grants.value))
const envError = computed(() => validateEnvironmentNames(environments.value))
const copyError = computed(() => (start.value === 'copy' && !copyFrom.value ? 'Choose an application' : null))
const invalid = computed(() => !!(nameError.value || envError.value || copyError.value))

async function submit() {
  if (invalid.value || busy.value) return
  const app = name.value.trim()
  busy.value = true
  error.value = null
  try {
    await createApp({
      name: app,
      format: format.value,
      environments: environments.value,
      // An untouched paste box means an empty file.
      content: start.value === 'paste' && content.value.trim() ? content.value : undefined,
      copyFrom: start.value === 'copy' ? (copyFrom.value ?? undefined) : undefined,
    })
    appDialogs.create = false
    await ctx.refresh()
    ctx.requestApp(app)
  } catch (e) {
    error.value =
      e instanceof FilesApiError ? { kind: e.kind, message: e.message } : { kind: 'network', message: 'Unexpected error.' }
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <v-dialog v-model="appDialogs.create" max-width="560" scrollable>
    <v-card title="New application">
      <!-- pt-2: the scrolling body would clip the first field's floating label. -->
      <v-card-text class="pt-2">
        <v-text-field
          v-model="name"
          label="Name"
          autocomplete="off"
          autofocus
          class="mb-3 font-mono"
          :error-messages="name ? (nameError ?? undefined) : undefined"
          :hint="APP_NAME_HINT"
          persistent-hint
          @keydown.enter="submit"
        />
        <v-select v-model="format" :items="formats" label="File format" class="mb-1" />

        <v-radio-group v-model="start" label="Default configuration" density="compact" class="mb-1">
          <v-radio label="Empty" value="empty" />
          <v-radio label="Paste it" value="paste" />
          <v-radio label="Copy from another application" value="copy" :disabled="!ctx.state.apps.length" />
        </v-radio-group>
        <v-textarea
          v-if="start === 'paste'"
          v-model="content"
          label="Default file content"
          :placeholder="emptyTemplate(format)"
          rows="6"
          spellcheck="false"
          class="font-mono mb-1"
        />
        <v-select
          v-if="start === 'copy'"
          v-model="copyFrom"
          :items="ctx.state.apps"
          label="Copy from"
          hint="Its default file and declared variables. Environment overrides are not copied."
          persistent-hint
          :error-messages="copyError ?? undefined"
          class="mb-3"
        />

        <v-combobox
          v-model="environments"
          :items="ctx.state.environments.map((e) => e.name)"
          label="Environments"
          multiple
          chips
          closable-chips
          autocomplete="off"
          :error-messages="envError ?? undefined"
          hint="Each gets an empty override file. Without one, that environment answers 404."
          persistent-hint
        />

        <v-alert v-if="error" :type="alertType(error.kind)" variant="tonal" class="mt-3">{{ error.message }}</v-alert>
      </v-card-text>
      <v-card-actions>
        <v-spacer />
        <v-btn @click="appDialogs.create = false">Cancel</v-btn>
        <v-btn color="primary" variant="flat" :disabled="invalid" :loading="busy" @click="submit">Create</v-btn>
      </v-card-actions>
    </v-card>
  </v-dialog>
</template>
