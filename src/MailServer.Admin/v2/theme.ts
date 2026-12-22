import { createVuetify } from 'vuetify'
import * as components from 'vuetify/components'
import * as directives from 'vuetify/directives'
import { zhHans } from 'vuetify/locale'
import SidePage from './components/SidePage.vue'

const field = { variant: 'outlined', density: 'compact', hideDetails: 'auto', color: 'primary' }

export default createVuetify({
  locale: { locale: 'zhHans', messages: { zhHans } },
  components: { ...components, VDialog: SidePage }, directives,
  theme: {
    defaultTheme: 'workspace',
    themes: {
      workspace: {
        dark: false,
        colors: {
          background: '#f6f8fa', surface: '#ffffff',
          primary: '#2860dc', secondary: '#44546a', info: '#2764dc',
          error: '#c33737', success: '#078361', warning: '#9a6000',
          'on-surface': '#182436', 'on-primary': '#ffffff',
          'surface-variant': '#e9eef6', 'on-surface-variant': '#41464d',
        },
        variables: {
          'border-color': '#dbe0e7', 'border-opacity': 1,
          'hover-opacity': 0.06, 'focus-opacity': 0.1,
        },
      },
    },
  },
  defaults: {
    VApp: { style: 'font-family:var(--font-family)' },
    VBtn: { rounded: 'md', elevation: 0, ripple: true },
    VCard: { elevation: 0, rounded: 'lg' },
    VTextField: field, VSelect: field, VAutocomplete: field, VTextarea: field,
    VCheckbox: { color: 'primary', density: 'compact' },
    VCheckboxBtn: { color: 'primary', density: 'compact' },
    VRadioGroup: { color: 'primary' },
    VSwitch: { color: 'primary', inset: true, density: 'compact' },
    VChip: { rounded: 'lg' },
    VDataTableServer: { density: 'comfortable' },
    VTooltip: { location: 'bottom' },
    VMenu: { transition: 'scale-transition', offset: 6 },
  },
})
