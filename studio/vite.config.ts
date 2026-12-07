import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Studio is served by the PublishIt host under /studio/. In development, `npm run dev` proxies the API to the host
// (dotnet run on http://localhost:8000), so the session cookie stays same-origin.
const api = process.env.PUBLISHIT_URL ?? "http://localhost:8000";

export default defineConfig({
  base: "/studio/",
  plugins: [react()],
  server: {
    port: 5173,
    proxy: {
      "/meta": api,
      "/studio/api": api,
    },
  },
  build: {
    outDir: "dist",
    chunkSizeWarningLimit: 6000, // Monaco is big; it is lazy-loaded with the SQL editor
  },
});
