import { copyFileSync } from 'node:fs'
for (const name of ['webmail-logo.svg', 'webmail-mark.svg']) copyFileSync('public/' + name, '../wwwroot/app/' + name)
