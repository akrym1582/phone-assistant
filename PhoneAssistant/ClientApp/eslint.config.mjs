import js from "@eslint/js";
import react from "@eslint-react/eslint-plugin";
import hooks from "eslint-plugin-react-hooks";
import { defineConfig, globalIgnores } from "eslint/config";
import ts from "typescript-eslint";
export default defineConfig(
  globalIgnores(["src/api/**", ".generated/**", "dist/**", "coverage/**"]),
  js.configs.recommended,
  ...ts.configs.recommended,
  { ...react.configs["recommended-typescript"], files: ["src/**/*.{ts,tsx}"] },
  {
    files: ["src/**/*.{ts,tsx}"],
    plugins: { "react-hooks": hooks },
    rules: hooks.configs.recommended.rules,
  },
);
