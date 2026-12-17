import { chromium } from "playwright-core";
import { mkdir } from "node:fs/promises";
import { join, resolve } from "node:path";

const dist = resolve("PhoneAssistant/ClientApp/dist");
const output = process.env.PHONE_DEMO_SCREENSHOTS || ".artifacts/admin-demo";
await mkdir(output, { recursive: true });
const now = new Date("2026-05-15T10:32:38+09:00");
const at = (seconds) => new Date(+now - seconds * 1000).toISOString();
const calls = ["answering", "transferring", "answering", "web_connected"].map(
  (status, i) => ({
    id: "CA" + String(i + 1).repeat(32),
    from: "050-0000-010" + (i + 1),
    status,
    started: at(98 + i * 30),
    transcripts: [],
  }),
);
calls[0].transcripts = [
  [
    36,
    "caller",
    "請求書の送付先が、知らない会社のアドレスになっているんです。",
  ],
  [
    27,
    "assistant",
    "ご心配をおかけしています。すでに送信されたかどうかは分かりますか？",
  ],
  [
    14,
    "caller",
    "はい。お客様の情報も入っているので、すぐに確認してほしいです。",
  ],
].map(([seconds, speaker, text]) => ({
  speaker,
  text,
  at: at(seconds),
  until: at(seconds - 4),
  segment: "demo",
}));
const rows = [
  {
    risk: "高",
    reason: "顧客情報を含む請求書が第三者に送信された可能性があります。",
    previousEmotion: "困惑",
    emotion: "不安",
    emotionReason: "送信先を心配し、すぐに確認してほしいと求めています。",
    summary: "請求書の誤送信について至急の確認を希望",
    category: "情報管理",
    urgency: "高",
    suggestion: "送信日時を確認し、情報管理の担当者に引き継いでください。",
  },
  {
    risk: "中",
    reason: "納品期限を過ぎています。",
    emotion: "不満",
    emotionReason: "先週から回答がないと訴えています。",
    summary: "納品の遅れについて担当者への転送を希望",
  },
  {
    risk: "低",
    reason: "通常の問い合わせです。",
    emotion: "平静",
    summary: "来月の営業時間を確認",
  },
  {
    risk: "低",
    reason: "通常の手続きです。",
    emotion: "安心",
    summary: "契約更新の手続きについて相談",
  },
].map((row, i) => ({
  ...row,
  id: calls[i].id,
  updated: at(5),
  live: true,
  references: [],
}));
const fixtures = {
  "/api/identity": { name: "デモ管理者", canEdit: true },
  "/api/center": { features: ["risk", "emotion", "assist"] },
  "/api/live": calls,
  "/api/insights/live": rows,
};
const browser = await chromium.launch({
  executablePath: process.env.PHONE_DEMO_BROWSER,
});
try {
  const page = await browser.newPage({
    viewport: { width: 1440, height: 1000 },
    locale: "ja-JP",
    timezoneId: "Asia/Tokyo",
  });
  await page.clock.setFixedTime(now);
  await page.route("**/*", (route) => {
    const url = new URL(route.request().url());
    if (url.origin !== "http://127.0.0.1") return route.abort();
    const path = url.pathname;
    if (fixtures[path]) return route.fulfill({ json: fixtures[path] });
    if (path === "/" || path.startsWith("/assets/"))
      return route.fulfill({
        path: join(dist, path === "/" ? "index.html" : path),
      });
    return route.abort();
  });
  await page.addInitScript(() => {
    window.EventSource = class extends EventTarget {
      constructor() {
        super();
        setTimeout(() => this.onopen?.(new Event("open")), 0);
      }
      close() {}
    };
  });
  await page.goto("http://127.0.0.1/#live");
  await page.getByText(rows[0].reason).waitFor({ timeout: 5000 });
  await page.evaluate(() => document.fonts.ready);
  await page.screenshot({
    path: join(output, "live-insights.png"),
    fullPage: true,
  });
  await page.setViewportSize({ width: 390, height: 844 });
  if (
    await page.evaluate(() => document.documentElement.scrollWidth > innerWidth)
  )
    throw new Error("画面幅を超えています");
  await page.screenshot({
    path: join(output, "live-insights-mobile.png"),
    fullPage: true,
  });
} finally {
  await browser.close();
}
