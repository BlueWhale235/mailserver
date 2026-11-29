<script setup>
import { ref, watch } from 'vue';
import { splitAddresses } from './compose-format.js';

const props = defineProps({
    field: { type: String, required: true },
    label: { type: String, required: true },
    draft: { type: String, required: true },
    selected: { type: Array, required: true },
    search: { type: Function, required: true }
});
const emit = defineEmits(['update:draft', 'add', 'remove']);
const inputId = 'compose-' + props.field;
const listId = inputId + '-suggestions';
const optionId = index => inputId + '-' + index;

const suggestions = ref([]);
const focused = ref(false);
const selectedIndex = ref(0);
let suppress = false;
watch([() => props.draft, focused], ([value, active], _, invalidate) => {
    suggestions.value = [];
    if (suppress) {
        suppress = false;
        return;
    }
    const term = splitAddresses(value).at(-1);
    if (!active || !term || term.length < 2) return;
    const controller = new AbortController();
    const timer = setTimeout(async () => {
        try {
            const results = await props.search(term, 0, controller.signal);
            if (!controller.signal.aborted) {
                suggestions.value = results.addresses.filter(address => !props.selected.includes(address)).slice(0, 6);
                selectedIndex.value = 0;
            }
        } catch {
            // The dedicated address book displays directory errors.
        }
    }, 160);
    invalidate(() => { clearTimeout(timer); controller.abort(); });
});

function choose(value) {
    const rest = splitAddresses(props.draft);
    if (suggestions.value.includes(value)) rest.pop();
    emit('add', [...rest, value]);
    suppress = true;
    emit('update:draft', '');
    suggestions.value = [];
}

function selectSuggestion(event) {
    if (event.isComposing) return;
    const entries = suggestions.value;
    if (event.key === 'Escape' && entries.length) {
        event.preventDefault();
        event.stopPropagation();
        suggestions.value = [];
        return;
    }
    if (entries.length && ['ArrowUp', 'ArrowDown'].includes(event.key)) {
        event.preventDefault();
        selectedIndex.value = (selectedIndex.value + entries.length + (event.key === 'ArrowUp' ? -1 : 1)) % entries.length;
        return;
    }
    if ((event.key === 'Enter' || event.key === ',' || event.key === ';') && props.draft.trim()) {
        event.preventDefault();
        if (event.key === 'Enter' && entries.length) {
            choose(entries[selectedIndex.value]);
        } else {
            emit('add', splitAddresses(props.draft));
            emit('update:draft', '');
        }
    }
}
</script>

<template>
    <div class="compose-recipient">
        <label :for="inputId">{{ label }}</label>
        <div class="compose-recipient-entry">
            <button v-for="address in selected" :key="address" class="recipient-chip" type="button"
                    :title="address" :aria-label="'移除' + label + ' ' + address" @click="emit('remove', address)">
                {{ address }} ×
            </button>
            <input :id="inputId" type="text" inputmode="email" autocomplete="off" spellcheck="false" role="combobox"
                   aria-autocomplete="list" :aria-expanded="String(suggestions.length > 0)"
                   :aria-controls="listId" :aria-activedescendant="suggestions.length ? optionId(selectedIndex) : undefined"
                   :value="draft" @focus="focused = true" @blur="focused = false"
                   @input="emit('update:draft', $event.target.value)" @keydown="selectSuggestion">
            <ul :id="listId" role="listbox" class="recipient-suggestions" :hidden="!suggestions.length">
                <li v-for="(address, index) in suggestions" :id="optionId(index)" :key="address"
                    role="option" :aria-selected="String(index === selectedIndex)" @mousedown.prevent @click="choose(address)">
                    {{ address }}
                </li>
            </ul>
        </div>
    </div>
</template>
