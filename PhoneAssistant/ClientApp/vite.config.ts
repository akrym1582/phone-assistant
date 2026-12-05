import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

const backend = process.env.PHONE_BACKEND ?? "http://localhost:5080";

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: Number(process.env.PHONE_VITE_PORT ?? 5173),
    strictPort: true,
    proxy: {
      "/operator": { target: backend, ws: true },
      ...Object.fromEntries(
        ["/api", "/auth", "/signin-oidc", "/signout-callback-oidc"].map(
          (path) => [path, backend],
        ),
      ),
    },
  },
});
