import { defineConfig } from "vite";
import { resolve } from "node:path";
import { getHttpsServerOptions } from "office-addin-dev-certs";
import legacy from "@vitejs/plugin-legacy";
import customProperties from "postcss-custom-properties";

// Office add-ins must be served over trusted HTTPS. office-addin-dev-certs
// creates and installs a localhost certificate on first run.
export default defineConfig(async ({ command }) => ({
  root: "src",
  // Relative asset paths: the built panel works from any folder, e.g. /office/.
  base: "./",
  plugins: [
    // Excel 2016 without a subscription shows the panel in Internet Explorer 11. Next to the
    // modern bundle goes an ES5 one with polyfills; IE loads it by itself (nomodule).
    legacy({
      targets: ["ie >= 11"],
      additionalLegacyPolyfills: ["whatwg-fetch", "abortcontroller-polyfill/dist/polyfill-patch-fetch"],
    }),
  ],
  // IE 11 has no CSS variables: every var() also gets its value from :root as a fallback.
  css: { postcss: { plugins: [customProperties({ preserve: true })] } },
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
