import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { chromium } from "playwright-core";

const root = process.env.PHONE_DEMO_SCREENSHOTS;
const origin = "http://127.0.0.1:" + process.env.PHONE_DEMO_APP_PORT;
const browser = await chromium.launch({
  executablePath: process.env.PHONE_DEMO_BROWSER || undefined,
  headless: true,
  args: ["--disable-dev-shm-usage", "--use-fake-device-for-media-stream"],
});
let operatorPlayback;
try {
  const page = await browser.newPage({
    viewport: { width: 1440, height: 900 },
    deviceScaleFactor: 1,
    locale: "ja-JP",
    timezoneId: "Asia/Tokyo",
  });
  const problems = [];
  page.on("pageerror", (error) => problems.push(error.message));

  async function screenshot(name) {
    await page.evaluate(() => document.fonts.ready);
    await page.screenshot({
      path: root + "/" + name + ".png",
      fullPage: true,
      animations: "disabled",
    });
    console.log("Captured " + name);
  }

  await page.goto(origin + "/#live");
  await page
    .getByRole("heading", { name: "ライブ監視", exact: true })
    .waitFor();
  await page.getByText("接続済み", { exact: true }).waitFor();
  await page.getByRole("button", { name: /815000000101/ }).click();
  await page.getByText("先月の請求書を再発行していただけますか？").waitFor();
  await page.getByRole("button", { name: /815000000102/ }).waitFor();
  await screenshot("live-monitor");

  await page.getByRole("link", { name: "受電履歴" }).click();
  await page.getByRole("heading", { name: "受電一覧" }).waitFor();
  const archived = page.getByRole("row", { name: /815000000104/ });
  await archived.waitFor();
  await screenshot("call-history");
  await archived.getByRole("button", { name: "開く" }).click();
  await page.getByRole("heading", { name: "録音・接続状況" }).waitFor();
  await page
    .getByText("電話の受付時間を教えてください。", { exact: true })
    .waitFor();
  await page.getByText("保存範囲と再生確認", { exact: true }).click();
  assert.equal(await page.locator("audio").count(), 1);
  const wavePath = await page.locator("audio").getAttribute("src");
  assert(wavePath);
  const wave = await page.request.get(origin + wavePath, {
    headers: { Range: "bytes=0-43" },
  });
  assert.equal(wave.status(), 206);
  assert.equal((await wave.body()).subarray(0, 4).toString(), "RIFF");
  assert.match(wave.headers()["content-range"], /^bytes 0-43\//);
  const media = page.locator("audio");
  await media.evaluate(async (element) => {
    const loaded = new Promise((resolve, reject) => {
      element.addEventListener("loadedmetadata", resolve, { once: true });
      element.addEventListener("error", reject, { once: true });
    });
    element.preload = "metadata";
    element.load();
    await loaded;
  });
  assert.equal(await media.evaluate((element) => element.duration), 6);
  await media.evaluate(async (element) => {
    element.muted = true;
    try {
      await element.play();
      await new Promise((resolve) =>
        element.addEventListener("timeupdate", resolve, { once: true }),
      );
      if (!(element.currentTime > 0)) {
        throw new Error("The recording did not advance");
      }
    } finally {
      element.pause();
      element.currentTime = 0;
      element.muted = false;
    }
  });
  await screenshot("call-detail");

  await page.getByRole("link", { name: "部署", exact: true }).click();
  await page.getByRole("heading", { name: "転送先の部署" }).waitFor();
  assert.equal(await page.getByRole("textbox", { name: "部署名" }).count(), 3);
  await screenshot("departments");

  await page.getByRole("link", { name: "設定", exact: true }).click();
  await page.getByRole("heading", { name: "営業時間と案内" }).waitFor();
  await page.getByRole("textbox", { name: "knowledge.csv" }).waitFor();
  await screenshot("configuration");

  const saved = await (await page.request.get(origin + "/api/settings")).json();
  const edit = page.getByRole("textbox", { name: "時間外の案内" });
  await edit.fill("画面確認用の案内です。");
  const putSettings = page.waitForResponse(
    (response) =>
      response.url().endsWith("/api/settings") &&
      response.request().method() === "PUT",
  );
  await page.getByRole("button", { name: "公開する", exact: true }).click();
  assert.equal((await putSettings).status(), 200);
  const updated = await (
    await page.request.get(origin + "/api/settings")
  ).json();
  assert.notEqual(updated.id, saved.id);
  assert.equal(updated.settings.closedMessage, "画面確認用の案内です。");
  const openAllDay = await page.request.put(origin + "/api/settings", {
    headers: { "X-Phone-Admin": "1" },
    data: {
      expected: updated.id,
      settings: {
        ...saved.settings,
        hours: {
          ...saved.settings.hours,
          days: [0, 1, 2, 3, 4, 5, 6],
          opens: "00:00:00",
          closes: "00:00:00",
        },
      },
    },
  });
  assert.equal(openAllDay.status(), 200);

  const callId = "CA00000000000000000000000000000099";
  async function twilio(path, form, signed) {
    const signature = createHmac(
      "sha1",
      "local-fixture-not-a-real-twilio-token",
    );
    signature.update("https://phone-fixture.example.test" + path);
    for (const key of Object.keys(form).sort())
      signature.update(key + form[key]);
    return page.request.post(origin + path, {
      form,
      headers: signed
        ? { "X-Twilio-Signature": signature.digest("base64") }
        : {},
    });
  }
  const form = {
    AccountSid: "AC00000000000000000000000000000001",
    CallSid: callId,
    From: "+815000000199",
    To: "+815000000100",
  };
  assert.equal((await twilio("/twilio/incoming", form, false)).status(), 401);
  const incoming = await twilio("/twilio/incoming", form, true);
  assert.equal(incoming.status(), 200);
  assert.match(await incoming.text(), /<Connect>\s*<Stream/);
  const finish = await twilio(
    "/twilio/status",
    { AccountSid: form.AccountSid, CallSid: callId, CallStatus: "completed" },
    true,
  );
  assert.equal(finish.status(), 204);
  const call = await (
    await page.request.get(origin + "/api/calls/" + callId)
  ).json();
  assert.equal(call.status, "completed");
  const operatorId =
    "00000000-0000-0000-0000-000000000001/00000000-0000-0000-0000-000000000002";
  await page.getByRole("link", { name: "部署", exact: true }).click();
  const department = page
    .locator(".department")
    .filter({ has: page.getByRole("textbox", { name: "部署名" }) })
    .first();
  await department
    .getByRole("checkbox", { name: "Web 受電", exact: true })
    .check();
  await department
    .getByRole("textbox", { name: /受電担当者の登録用 ID/ })
    .fill(operatorId);
  await screenshot("operator-department");

  await page.context().grantPermissions(["microphone"], { origin });
  const separator = "\u001e";
  let notifyOperator;
  await page.routeWebSocket(/\/operator\/hub$/, (connection) => {
    function send(value) {
      connection.send(JSON.stringify(value) + separator);
    }

    notifyOperator = () =>
      send({
        type: 1,
        target: "Incoming",
        arguments: [
          {
            id: "example",
            department: "営業",
            purpose: "見積もりについて相談したい",
            expires: new Date(Date.now() + 20000).toISOString(),
          },
        ],
      });
    connection.onMessage((data) => {
      for (const frame of data.toString().split(separator).filter(Boolean)) {
        const event = JSON.parse(frame);
        if (event.protocol === "json") {
          send({});
        } else if (event.type === 1) {
          const responses = {
            Profile: { id: operatorId, departments: ["sales"] },
            SetWaiting: event.arguments[0] ? ["sales"] : [],
            Accept: "a".repeat(64),
          };
          assert.ok(Object.hasOwn(responses, event.target), event.target);
          send({
            type: 3,
            invocationId: event.invocationId,
            result: responses[event.target],
          });
        }
      }
    });
  });
  await page.routeWebSocket(/\/operator\/audio\/example$/, (connection) => {
    connection.onMessage((data) => {
      if (data === "a".repeat(64)) {
        let position = 0;
        operatorPlayback = setInterval(() => {
          const frame = Buffer.alloc(320);
          for (let sample = 0; sample < 160; sample++, position++) {
            const angle = (2 * Math.PI * 300 * position) / 8000;
            const envelope = 0.75 + 0.25 * Math.sin(position / 340);
            const value =
              envelope * (14000 * Math.sin(angle) + 4800 * Math.sin(angle * 2));
            frame.writeInt16LE(Math.round(value), sample * 2);
          }
          connection.send(frame);
        }, 20);

        const caption = (speaker, text, final) =>
          connection.send(
            JSON.stringify({ type: "caption", speaker, text, final }),
          );
        connection.send(
          JSON.stringify({ type: "captionStatus", status: "ready" }),
        );
        caption(
          "caller",
          "来月の導入を検討しています。見積もりをお願いできますか？",
          true,
        );
        caption(
          "operator",
          "承知しました。ご利用予定の人数を教えていただけますか？",
          true,
        );
        caption("caller", "まずは30名ほどで", false);
      } else if (data === "end") {
        clearInterval(operatorPlayback);
        connection.close();
      }
    });
  });
  await page.getByRole("link", { name: "受電", exact: true }).click();
  await page.getByText(operatorId, { exact: true }).waitFor();
  const waiting = page.getByRole("checkbox", { name: "受電待機中" });
  await waiting.click();
  await waiting.and(page.locator(":checked:enabled")).waitFor();
  assert.equal(await waiting.isChecked(), true);
  await screenshot("operator-waiting");

  assert.ok(notifyOperator);
  notifyOperator();
  await page.getByText("営業への着信", { exact: true }).waitFor();
  await screenshot("operator-incoming");

  await page.getByRole("button", { name: "応答", exact: true }).click();
  await page.getByRole("heading", { name: "通話中", exact: true }).waitFor();
  await page.getByRole("combobox", { name: "マイク", exact: true }).waitFor();
  await page
    .getByRole("combobox", { name: "音声出力先", exact: true })
    .waitFor();
  await page
    .getByRole("log")
    .getByText(/ご利用予定の人数/)
    .waitFor();
  await page
    .locator(".operator-partial")
    .filter({ hasText: "まずは30名ほどで" })
    .waitFor();
  await page.waitForFunction(() => {
    const canvas = document.querySelectorAll(".operator-wave canvas")[1];
    return canvas
      ?.getContext("2d")
      .getImageData(0, 0, canvas.width, canvas.height / 2 - 3)
      .data.some(Boolean);
  });
  await screenshot("operator-connected");
  await page.getByRole("button", { name: "終話", exact: true }).click();
  await page.getByText("音声接続が終了しました。").waitFor();
  assert.deepEqual(problems, []);
  console.log(
    "Verified SSE, settings publication, signed mock Twilio webhooks, and WAV byte ranges via Azurite.",
  );
} finally {
  clearInterval(operatorPlayback);
  await browser.close();
}
