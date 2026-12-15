import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import { readFileSync } from 'node:fs'
import process from 'node:process'
import { fileURLToPath } from 'node:url'

// 14B/S5: prioriza COMMANDCENTER_RELEASE_VERSION (build-release) y cae a Directory.Build.props en dev.
// Si el archivo no existe o no tiene <Version>, se usa un valor seguro sin romper el build.
function readAppVersion() {
  const releaseVersion = process.env.COMMANDCENTER_RELEASE_VERSION?.trim()
  if (releaseVersion) {
    return releaseVersion
  }
  try {
    const propsPath = fileURLToPath(new URL('../Directory.Build.props', import.meta.url))
    const match = /<Version>([^<]+)<\/Version>/.exec(readFileSync(propsPath, 'utf8'))
    return match ? match[1].trim() : '0.0.0'
  } catch {
    return '0.0.0'
  }
}

const appVersion = readAppVersion()

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  define: {
    __APP_VERSION__: JSON.stringify(appVersion),
  },
  build: {
    outDir: '../Backend.API/wwwroot',
    emptyOutDir: true,
  },
  server: {
    port: 5173,
  },
})
