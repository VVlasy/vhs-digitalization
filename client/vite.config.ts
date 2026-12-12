import { defineConfig } from "vitest/config";
import react from "@vitejs/plugin-react";

// The SPA is built into the API project's wwwroot so the .NET app serves it as
// static content from a single process — same arrangement as the portfolio site.
export default defineConfig({
  plugins: [react()],
  build: {
    outDir: "../server/wwwroot",
    emptyOutDir: true,
  },
  server: {
    port: 5173,
    proxy: {
      "/api": { target: "http://localhost:5080" },
      // ws: true — the live status hub is a WebSocket.
      "/hub": { target: "http://localhost:5080", ws: true },
      "/preview": { target: "http://localhost:5080" },
    },
  },
  test: {
    environment: "jsdom",
    globals: true,
    setupFiles: "./src/test/setup.ts",
  },
});
