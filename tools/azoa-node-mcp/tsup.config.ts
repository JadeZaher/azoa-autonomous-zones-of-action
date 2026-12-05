import { defineConfig } from "tsup";

// Bundles the azoa-node-cli modules it imports, so dist/index.js runs with no node_modules.
export default defineConfig({
  entry: { index: "src/index.ts" },
  format: ["esm"],
  dts: false,
  sourcemap: false,
  clean: true,
  banner: { js: "#!/usr/bin/env node" },
  target: "node22",
});
