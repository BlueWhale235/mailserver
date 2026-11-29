import { readFileSync } from 'node:fs';
import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';

const notices = ['vue-LICENSE.txt', 'zero-ui-LICENSE.txt'].map(file =>
    readFileSync(new URL('./licenses/' + file, import.meta.url), 'utf8').trim()
);
const licenseBanner = ['/*!', notices.join('\n\n'), '*/'].join('\n');

export default defineConfig({
    plugins: [vue()],
    build: {
        outDir: '../wwwroot',
        emptyOutDir: true,
        rolldownOptions: {
            output: { postBanner: licenseBanner }
        }
    }
});
