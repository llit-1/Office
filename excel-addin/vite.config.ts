import { defineConfig } from "vite";
import { resolve } from "node:path";
import { getHttpsServerOptions } from "office-addin-dev-certs";

// Office add-ins must be served over trusted HTTPS. office-addin-dev-certs
// creates and installs a localhost certificate on first run.
export default defineConfig(async ({ command }) => ({
  root: "src",
  // Relative asset paths: the built panel works from any folder, e.g. /office/.
  base: "./",
  build: {
    outDir: "../dist",
    emptyOutDir: true,
    rollupOptions: {
      input: {
        taskpane: resolve(__dirname, "src/taskpane.html"),
        commands: resolve(__dirname, "src/commands.html"),
      },
    },
  },
  server: {
    port: 3000,
    strictPort: true,
    https: command === "serve" ? await getHttpsServerOptions() : undefined,
    // The panel calls /api/... on its own origin, as it does when served by the portal.
    // In development those requests go to a locally running Office.Server.
    proxy: {
      "/api": {
        target: process.env.PORTAL_URL ?? "http://localhost:7026",
        changeOrigin: true,
        secure: false,
      },
    },
  },
}));
