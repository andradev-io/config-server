// The "New application" and "Delete application" dialogs are mounted once in App.vue; any screen opens them here.
import { reactive } from 'vue'

export const appDialogs = reactive<{ create: boolean; remove: string | null }>({ create: false, remove: null })
export const openNewApp = () => void (appDialogs.create = true)
export const openDeleteApp = (app: string) => void (appDialogs.remove = app)
