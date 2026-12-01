import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// The UI is served by HSAssist.Server from its wwwroot. In development, `npm run dev` proxies
// the API to a server started with `dotnet run --project src/HSAssist.Server`.
export default defineConfig({
  plugins: [react()],
  build: { outDir: '../HSAssist.Server/wwwroot', emptyOutDir: true },
  server: { proxy: { '/api': 'http://127.0.0.1:5290' } },
})
