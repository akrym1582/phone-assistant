import "@testing-library/jest-dom/vitest";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { AxiosError, type AxiosAdapter, type AxiosResponse } from "axios";
import { SWRConfig } from "swr";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { App } from "../app";
import type { CallPage, CallRecord, PublishedSettings } from "../api/@types";

const request = vi.hoisted(() => vi.fn<AxiosAdapter>());

vi.mock("axios", async (importOriginal) => {
  const axios = await importOriginal<typeof import("axios")>();
  const create = axios.default.create.bind(axios.default);
  return {
    ...axios,
    default: Object.assign(axios.default, {
      create: (config?: Parameters<typeof axios.default.create>[0]) =>
        create({ ...config, adapter: request }),
    }),
  };
});

class TestEventSource extends EventTarget {
  static connections: TestEventSource[] = [];
  readonly close = vi.fn();
  onopen: (() => void) | null = null;
  onerror: (() => void) | null = null;

  constructor(readonly url: string) {
    super();
    TestEventSource.connections.push(this);
  }

  update(id: string, call: CallRecord | null) {
    this.dispatchEvent(
      new MessageEvent("update", { data: JSON.stringify({ id, call }) }),
    );
  }
}

const started = "2026-03-01T01:00:00Z";
const ended = "2026-03-01T01:03:00Z";
const call: CallRecord = {
  id: "CA0123456789abcdef0123456789abcdef",
  from: "+819011112222",
  started,
  publicationId: "original-1",
  knowledgeVersion: "knowledge-1",
};
const publication: PublishedSettings = {
  id: "original-1",
  knowledgeVersion: "knowledge-1",
  agentVersion: "v1",
  settings: {
    promptsYaml: "greeting: お電話ありがとうございます",
    knowledgeCsv: "id,category,question,answer,keywords\n",
    departments: [],
    notice: "音声を録音します",
    hours: {
      days: [1, 2, 3, 4, 5],
      opens: "09:00:00",
      closes: "17:00:00",
      timeZone: "Asia/Tokyo",
    },
    closedMessage: "営業時間外です",
    record: true,
    retentionDays: 30,
    segmentSeconds: 1,
  },
};

type Reply = { data?: unknown; status?: number };
type Routes = Record<
  string,
  Reply | ((config: AxiosResponse["config"]) => Reply)
>;

function mockApi(routes: Routes) {
  request.mockImplementation(async (config) => {
    const key = [config.method?.toUpperCase(), config.url].join(" ");
    const route = routes[key];
    if (!route) throw new Error("モックが設定されていない API " + key);
    const { data, status = 200 } =
      typeof route === "function" ? route(config) : route;
    const response: AxiosResponse = {
      data,
      status,
      config,
      headers: {},
      statusText: String(status),
    };
    if (status >= 400)
      throw new AxiosError(
        "HTTP " + status,
        undefined,
        config,
        undefined,
        response,
      );
    return response;
  });
}

function openPage(hash = "") {
  window.history.replaceState(null, "", "/" + hash);
  const user = userEvent.setup();
  const view = render(
    <SWRConfig
      value={{
        provider: () => new Map(),
        shouldRetryOnError: false,
        revalidateOnFocus: false,
      }}
    >
      <App />
    </SWRConfig>,
  );
  return { user, ...view };
}

beforeEach(() => {
  request.mockReset();
  TestEventSource.connections = [];
  vi.stubGlobal("EventSource", TestEventSource);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.history.replaceState(null, "", "/");
});

describe("認証", () => {
  it("未認証の場合は Entra ID のサインインを案内する", async () => {
    mockApi({ "GET /api/identity": { status: 401 } });
    openPage();
    expect(
      await screen.findByRole("link", { name: "Entra ID でサインイン" }),
    ).toHaveAttribute("href", "/auth/sign-in");
    expect(screen.queryByRole("navigation")).not.toBeInTheDocument();
  });

  it("ロールがない場合は権限不足を表示する", async () => {
    mockApi({ "GET /api/identity": { status: 403 } });
    openPage();
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "アクセス権限がありません",
    );
    expect(
      screen.queryByRole("link", { name: "Entra ID でサインイン" }),
    ).not.toBeInTheDocument();
  });

  it("サインアウト後にサインイン画面へ戻る", async () => {
    let signedIn = true;
    mockApi({
      "GET /api/identity": () =>
        signedIn
          ? { data: { name: "閲覧者", canEdit: false } }
          : { status: 401 },
      "POST /auth/sign-out": () => {
        signedIn = false;
        return { status: 204 };
      },
      "GET /api/settings": { data: publication },
    });
    const { user } = openPage("#settings");
    await user.click(
      await screen.findByRole("button", { name: "サインアウト" }),
    );
    expect(
      await screen.findByRole("link", { name: "Entra ID でサインイン" }),
    ).toBeVisible();
    expect(screen.queryByRole("navigation")).not.toBeInTheDocument();
  });
});

describe("設定と部署", () => {
  it("共有ストレージ未設定時は設定値を維持して録音と自動復旧の停止を表示する", async () => {
    mockApi({
      "GET /api/identity": { data: { name: "編集者", canEdit: true } },
      "GET /api/settings": { data: publication },
      "GET /operator/config": {
        data: { recordingConfigured: false, nttRecoveryUnavailable: true },
      },
    });
    openPage("#settings");
    expect(
      await screen.findByText(/Blob Storage が未設定のため、録音設定/),
    ).toBeVisible();
    expect(screen.getByText(/NTT 音声の自動復旧は無効/)).toBeVisible();
    expect(screen.getByLabelText("AI と担当者の応答を録音する")).toBeChecked();
  });
  it("閲覧者には設定値を表示し、編集と公開は無効にする", async () => {
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/settings": { data: publication },
    });
    openPage("#settings");
    const yaml = await screen.findByRole("textbox", { name: "prompts.yaml" });
    expect(yaml).toHaveValue(publication.settings.promptsYaml);
    expect(yaml).toBeDisabled();
    expect(
      screen.queryByRole("button", { name: "公開する" }),
    ).not.toBeInTheDocument();
  });

  it("部署を追加し、編集を始めた版を付けて公開する", async () => {
    mockApi({
      "GET /api/identity": { data: { name: "編集者", canEdit: true } },
      "GET /api/settings": { data: publication },
      "PUT /api/settings": (config) => {
        expect(config.headers.get("X-Phone-Admin")).toBe("1");
        expect(JSON.parse(config.data)).toEqual({
          expected: publication.id,
          settings: {
            ...publication.settings,
            departments: [
              expect.objectContaining({
                name: "請求",
                description: "請求書と支払い",
                number: "+81312345678",
                enabled: true,
              }),
            ],
          },
        });
        return {
          data: {
            ...publication,
            id: "updated-2",
            agentVersion: "v2",
            settings: JSON.parse(config.data).settings,
          },
        };
      },
    });
    const { user } = openPage("#departments");
    await user.click(await screen.findByRole("button", { name: "部署を追加" }));
    await user.type(screen.getByRole("textbox", { name: "部署名" }), "請求");
    await user.type(
      screen.getByRole("textbox", { name: "担当する業務" }),
      "請求書と支払い",
    );
    await user.type(
      screen.getByRole("textbox", { name: "転送先番号" }),
      "+81312345678",
    );
    await user.click(screen.getByRole("button", { name: "公開する" }));
    expect(await screen.findByText(/Live v2/)).toBeVisible();
    expect(screen.getByRole("textbox", { name: "部署名" })).toHaveValue("請求");
  });

  it("公開が競合したら API の案内を表示し、編集内容を保持する", async () => {
    mockApi({
      "GET /api/identity": { data: { name: "編集者", canEdit: true } },
      "GET /api/settings": { data: publication },
      "PUT /api/settings": {
        status: 409,
        data: { detail: "最新の設定を読み込み直してください。" },
      },
    });
    const { user } = openPage("#settings");
    const yaml = await screen.findByRole("textbox", { name: "prompts.yaml" });
    await user.clear(yaml);
    await user.type(yaml, "greeting: 受付です");
    await user.click(screen.getByRole("button", { name: "公開する" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "最新の設定を読み込み直してください。",
    );
    expect(yaml).toHaveValue("greeting: 受付です");
    expect(screen.getByRole("button", { name: "公開する" })).toBeEnabled();
  });
});

describe("ライブ監視", () => {
  it("一覧のバッジと選択した通話の分析を通話 ID で対応させる", async () => {
    const second = { ...call, id: "console-test", from: "AI 会話テスト" };
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/center": { data: { features: ["risk", "emotion", "assist"] } },
      "GET /api/live": { data: [call, second] },
      "GET /api/insights/live": {
        data: [
          {
            id: second.id,
            live: true,
            risk: "低",
            emotion: "平静",
            reason: "営業時間の照会",
            updated: started,
          },
          {
            id: call.id,
            live: true,
            risk: "高",
            emotion: "不安",
            previousEmotion: "困惑",
            emotionReason: "確認を急いでいる",
            reason: "誤送信の可能性",
            suggestion: "送信先を確認",
            updated: started,
          },
        ],
      },
    });
    const { user } = openPage();
    await user.click(
      await screen.findByRole("button", {
        name: /819011112222.*高リスク.*不安/,
      }),
    );
    expect(screen.getByText("確認を急いでいる")).toBeVisible();
    expect(screen.getByText("困惑")).toBeVisible();
    expect(screen.getByText("送信先を確認")).toBeVisible();
    await user.click(
      screen.getByRole("button", { name: /AI 会話テスト.*低リスク.*平静/ }),
    );
    expect(screen.getByText("営業時間の照会")).toBeVisible();
    expect(screen.queryByText("誤送信の可能性")).toBeNull();
  });

  it("再接続時に差分が先に届いても終了した通話を消す", async () => {
    const replacement = {
      ...call,
      id: "CA99999999999999999999999999999999",
      from: "+819099998888",
    };
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/live": { data: [call] },
    });
    const fallback = request.getMockImplementation()!;
    let releaseSnapshot!: () => void;
    const snapshotReleased = new Promise<void>((resolve) => {
      releaseSnapshot = resolve;
    });
    let pauseSnapshot = false;
    let refreshStarted = false;
    request.mockImplementation(async (config) => {
      if (config.url === "/api/live" && pauseSnapshot) {
        refreshStarted = true;
        await snapshotReleased;
        return {
          config,
          status: 200,
          statusText: "OK",
          headers: {},
          data: [replacement],
        };
      }
      return fallback(config);
    });

    openPage();
    await screen.findByRole("button", { name: /819011112222/ });
    const stream = TestEventSource.connections[0];
    pauseSnapshot = true;
    act(() => stream.dispatchEvent(new Event("reset")));
    expect(refreshStarted).toBe(true);
    act(() =>
      stream.update(replacement.id, { ...replacement, status: "transferring" }),
    );
    await act(async () => releaseSnapshot());
    expect(
      await screen.findByRole("button", { name: /819099998888.*転送中/ }),
    ).toBeVisible();
    expect(
      screen.queryByRole("button", { name: /819011112222/ }),
    ).not.toBeInTheDocument();
  });

  it("SSE で通話を追加・更新・削除し、再接続で一覧を取得し直す", async () => {
    let snapshot: CallRecord[] = [];
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/live": () => ({ data: snapshot }),
    });
    const { unmount } = openPage();
    await screen.findByText("進行中の通話はありません");
    const stream = TestEventSource.connections[0];
    expect(stream.url).toBe("/api/live/events");
    act(() => {
      stream.onopen?.();
      stream.update(call.id, { ...call, status: "answering" });
    });
    expect(
      await screen.findByRole("button", { name: /AI応答中/ }),
    ).toBeVisible();
    expect(screen.getByText("接続済み")).toBeVisible();
    await userEvent.click(screen.getByText("通話タイムライン"));
    act(() =>
      stream.update(call.id, {
        ...call,
        status: "transferring",
        aiSessions: [{ id: "ai-session", started }],
        transcripts: [
          {
            segment: "ai-session",
            speaker: "caller",
            at: started,
            until: started,
            text: "請求書について",
          },
        ],
      }),
    );
    expect(await screen.findByText("請求書について")).toBeVisible();
    expect(screen.getByText("AI 接続")).toBeVisible();
    expect(screen.queryByText("終話")).toBeNull();
    act(() => stream.update(call.id, null));
    expect(await screen.findByText("進行中の通話はありません")).toBeVisible();

    snapshot = [{ ...call, from: "+819033334444" }];
    act(() => {
      stream.onerror?.();
      stream.dispatchEvent(new Event("reset"));
    });
    expect(screen.getByText("再接続中")).toBeVisible();
    expect(
      await screen.findByRole("button", { name: /819033334444/ }),
    ).toBeVisible();

    const removeListener = vi.spyOn(stream, "removeEventListener");
    unmount();
    expect(removeListener).toHaveBeenCalledWith("reset", expect.any(Function));
    expect(removeListener).toHaveBeenCalledWith("update", expect.any(Function));
    expect(stream.close).toHaveBeenCalledOnce();
  });
});

describe("受電履歴", () => {
  it("終話後の確定録音と再分析を開いたままの詳細に反映する", async () => {
    vi.useFakeTimers();
    try {
      let revision = "draft";
      const recent = new Date().toISOString();
      mockApi({
        "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
        "GET /api/calls": { data: { total: 0, items: [] } },
        ["GET /api/calls/" + call.id]: () => ({
          data: {
            ...call,
            ended: recent,
            record: true,
            recordingReady: true,
            analysisState: "done",
            assessment: { summary: revision === "draft" ? "更新前" : "更新後" },
            segments: [
              {
                id: "web",
                started,
                operatorAudio: true,
                available: true,
                transcriptionStatus: "completed",
                playbackRevision: revision,
              },
            ],
          },
        }),
      });
      const { container } = openPage("#history/" + call.id);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(50);
      });
      expect(screen.getByText("更新前")).toBeVisible();
      revision = "full";
      await act(async () => {
        await vi.advanceTimersByTimeAsync(5100);
      });
      expect(screen.getByText("更新後")).toBeVisible();
      expect(container.querySelector("audio")).toHaveAttribute(
        "src",
        "/api/calls/" + call.id + "/recordings/web?revision=full",
      );
    } finally {
      vi.useRealTimers();
    }
  });

  it("電話番号と結果で絞り込み、詳細で部分録音と文字起こしを確認できる", async () => {
    const result: CallPage = {
      total: 1,
      items: [
        {
          ...call,
          personName: "担当A",
          summary: "支払先の変更",
          risk: "高",
          analysisState: "done",
          mailState: "sent",
          ended,
          status: "transferred",
          department: "請求",
          partial: true,
        },
      ],
    };
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/calls": ({ params }) => ({
        data:
          params?.q === "支払先 変更" &&
          params?.number === call.from &&
          params?.status === "transferred"
            ? result
            : { total: 0, items: [] },
      }),
      ["GET /api/calls/" + call.id]: {
        data: {
          ...call,
          ended,
          record: true,
          recordingReady: true,
          assessment: {
            risk: "高",
            reason: "急な送金要求",
            advice: "本人確認",
            summary: "支払先の変更",
            caller: "不明",
            callback: "不要",
          },
          partial: true,
          segments: [
            {
              id: "segment-a",
              started,
              available: true,
              operatorAudio: true,
              transcriptionStatus: "missing",
            },
            { id: "segment-b", started, available: true, operatorAudio: false },
            { id: "segment-c", started, available: false },
          ],
          ranges: [
            { from: started, to: ended, kind: "missing", track: "caller" },
          ],
          transcripts: [
            {
              segment: "ai-session",
              speaker: "assistant",
              at: started,
              until: started,
              text: "担当部署におつなぎします。",
            },
          ],
        } satisfies CallRecord,
      },
    });
    const { user, container } = openPage("#history");
    await screen.findByText("該当する受電履歴はありません");
    await user.type(screen.getByLabelText("全文検索"), "支払先 変更");
    await user.type(
      screen.getByRole("textbox", { name: "電話番号" }),
      call.from,
    );
    await user.selectOptions(
      screen.getByRole("combobox", { name: "結果" }),
      "transferred",
    );
    await user.click(screen.getByRole("button", { name: "絞り込む" }));
    expect(await screen.findByRole("cell", { name: call.from })).toBeVisible();
    expect(screen.getByRole("cell", { name: "高" })).toBeVisible();
    await user.click(screen.getByRole("button", { name: "開く" }));
    expect(
      await screen.findByRole("heading", { name: "録音・接続状況" }),
    ).toBeVisible();
    expect(
      screen.getByRole("heading", { name: "通話タイムライン" }),
    ).toBeVisible();
    expect(screen.getByText("通話時間 03:00")).toBeVisible();
    expect(screen.getByText("部分録音")).toBeVisible();
    expect(screen.getByText(/記録欠落.*Azure Speech/)).toBeVisible();
    expect(screen.queryByText("ナレッジ化支援")).toBeNull();
    expect(screen.queryByText("操作監査ログ")).toBeNull();
    expect(screen.getByRole("heading", { name: "AI 通話要約" })).toBeVisible();
    expect(screen.getByText(/急な送金要求/)).toBeVisible();
    expect(screen.getByText("担当部署におつなぎします。")).toBeVisible();
    expect(container.querySelector("audio")).toHaveAttribute(
      "src",
      "/api/calls/" + call.id + "/recordings/segment-a",
    );
    const link = screen.getByRole("link", {
      name: "区間 1 の音声ファイルダウンロード",
    });
    expect(link).toHaveAttribute("download");
    expect(link).toHaveAttribute("title", "音声ファイルダウンロード");
    expect(link.querySelector("svg")).toBeInTheDocument();
    expect(link.textContent).toBe("");
    expect(link).toHaveAttribute(
      "href",
      "/api/calls/" + call.id + "/recordings/segment-a?download=true",
    );
    expect(
      screen.getAllByRole("link", { name: /音声ファイルダウンロード/ }),
    ).toHaveLength(2);
    expect(
      screen.getByRole("link", { name: "区間 2 の音声ファイルダウンロード" }),
    ).toHaveAttribute(
      "href",
      "/api/calls/" + call.id + "/recordings/segment-b?download=true",
    );
    await user.click(screen.getByRole("button", { name: "履歴へ戻る" }));
    expect(await screen.findByRole("cell", { name: call.from })).toBeVisible();
  });
});

it("転送元不明時の応対と報告先を個人登録なしで公開できる", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/settings": { data: publication },
    "PUT /api/settings": (config) => {
      const settings = JSON.parse(config.data).settings;
      expect(settings.unknownForwarder).toEqual({
        allowQa: false,
        allowTransfer: true,
        notify: true,
        email: "desk@example.com",
      });
      return {
        data: { ...publication, id: "next", agentVersion: "desk", settings },
      };
    },
  });
  const { user } = openPage("#people");
  await user.click(await screen.findByLabelText("転送元不明時のQA対応"));
  expect(screen.getByLabelText("転送元不明時の部署転送")).toBeChecked();
  expect(screen.getByLabelText("転送元不明時のメール報告")).toBeChecked();
  const email = screen.getByLabelText("転送元不明時の報告先メールアドレス");
  expect(email).not.toBeRequired();
  await user.type(email, "desk@example.com");
  await user.click(screen.getByRole("button", { name: "公開する" }));
  expect(await screen.findByText(/Live desk/)).toBeVisible();
  await user.click(screen.getByRole("button", { name: "既定に戻す" }));
  expect(screen.getByLabelText("転送元不明時のQA対応")).toBeChecked();
  expect(screen.getByLabelText("転送元不明時のメール報告")).toBeChecked();
  expect(
    screen.getByLabelText("転送元不明時の報告先メールアドレス"),
  ).toHaveValue("");
  expect(screen.getByText(/管理者の報告先メールアドレスが空欄/)).toBeVisible();
});

it("転送元不明時の報告先が空欄でもメール報告をオンのまま公開できる", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/settings": { data: publication },
    "PUT /api/settings": (config) => {
      const settings = JSON.parse(config.data).settings;
      expect(settings.unknownForwarder).toMatchObject({
        notify: true,
        email: "",
        allowTransfer: false,
      });
      return {
        data: { ...publication, id: "next", agentVersion: "empty", settings },
      };
    },
  });
  const { user } = openPage("#people");
  await user.click(await screen.findByLabelText("転送元不明時の部署転送"));
  await user.click(screen.getByRole("button", { name: "公開する" }));
  expect(await screen.findByText(/Live empty/)).toBeVisible();
  expect(screen.getByLabelText("転送元不明時のメール報告")).toBeChecked();
});

it("転送元不明時の明示的なメール報告オフを維持する", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/settings": {
      data: {
        ...publication,
        settings: {
          ...publication.settings,
          unknownForwarder: {
            allowQa: true,
            allowTransfer: false,
            notify: false,
            email: "desk@example.com",
          },
        },
      },
    },
  });
  openPage("#people");
  expect(
    await screen.findByLabelText("転送元不明時のメール報告"),
  ).not.toBeChecked();
});

it("個人設定のQAを無効のまま部署転送だけ許可して公開できる", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/settings": { data: publication },
    "PUT /api/settings": (config) => {
      const settings = JSON.parse(config.data).settings;
      expect(settings.people[0]).toMatchObject({
        allowQa: false,
        allowTransfer: true,
        notify: true,
        prompt: "伝言を確認",
        number: "09012345678",
      });
      return {
        data: { ...publication, id: "new", agentVersion: "personal", settings },
      };
    },
  });
  const { user } = openPage("#people");
  await user.click(await screen.findByRole("button", { name: "個人を追加" }));
  expect(screen.getByRole("checkbox", { name: "QA対応" })).not.toBeChecked();
  expect(screen.getByRole("checkbox", { name: "部署転送" })).not.toBeChecked();
  expect(screen.getByRole("checkbox", { name: "メール報告" })).toBeChecked();
  expect(screen.getByLabelText("最初の挨拶")).toHaveAttribute(
    "placeholder",
    expect.stringContaining("{name}"),
  );
  for (const [name, value] of [
    ["氏名", "担当A"],
    ["転送元電話番号", "09012345678"],
    ["報告先メールアドレス", "a@example.com"],
    ["カスタムプロンプト", "伝言を確認"],
  ] as const) {
    await user.type(screen.getByLabelText(name), value);
  }
  await user.click(screen.getByRole("checkbox", { name: "部署転送" }));
  await user.click(screen.getByRole("button", { name: "公開する" }));
  expect(await screen.findByText(/Live personal/)).toBeVisible();
});

describe("ナレッジ", () => {
  const settings = {
    ...publication.settings,
    knowledgeCsv:
      'category,id,question,answer,keywords,extra\n営業,001,何時までですか,"平日,17時\n土曜,12時",閉店,残す\n',
  };
  it("閲覧者は回答やキーワードを検索でき、編集はできない", async () => {
    mockApi({
      "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
      "GET /api/settings": { data: { ...publication, settings } },
    });
    const { user } = openPage("#knowledge");
    const search = await screen.findByRole("searchbox");
    await user.type(search, "１７時 閉店");
    expect(screen.getByText("何時までですか")).toBeVisible();
    expect(screen.queryByRole("button", { name: "編集" })).toBeNull();
    await user.type(search, " 他");
    expect(screen.getByText(/条件に一致/)).toBeVisible();
  });
  it("IDの重複を防ぎ、追加・編集・削除後も列順と追加列を保って公開する", async () => {
    const publish = vi.fn();
    mockApi({
      "GET /api/identity": { data: { name: "編集者", canEdit: true } },
      "GET /api/settings": { data: { ...publication, settings } },
      "PUT /api/settings": (config) => {
        const body = JSON.parse(config.data);
        publish(body);
        return { data: { ...publication, id: "new", settings: body.settings } };
      },
    });
    const { user } = openPage("#knowledge");
    await user.click(await screen.findByText("ナレッジを追加"));
    const id = screen.getByLabelText(/ID（必須/);
    await user.type(id, "001");
    await user.type(screen.getByLabelText(/質問（必須/), "場所は？");
    await user.type(screen.getByLabelText(/回答（必須/), "東京");
    await user.click(screen.getByText("下書きに反映"));
    expect(screen.getByRole("alert")).toHaveTextContent("既に");
    await user.type(id, "2");
    await user.click(screen.getByText("下書きに反映"));
    expect(screen.getByText("場所は？")).toBeVisible();
    await user.selectOptions(screen.getByRole("combobox"), "営業");
    await user.click(screen.getByText("編集"));
    await user.type(screen.getByLabelText(/質問（必須/), "？");
    await user.click(screen.getByText("下書きに反映"));
    vi.spyOn(window, "confirm").mockReturnValueOnce(true);
    await user.click(screen.getAllByText("削除")[0]);
    expect(screen.queryByText("場所は？")).toBeNull();
    await user.click(screen.getByText("公開する"));
    await waitFor(() =>
      expect(publish).toHaveBeenCalledWith({
        expected: publication.id,
        settings: {
          ...settings,
          knowledgeCsv: settings.knowledgeCsv.replace("ですか", "ですか？"),
        },
      }),
    );
  });
});

it("ダッシュボードの受電数は期間に依存せず、実通話の開始と終了で集計も更新する", async () => {
  const dashboard = vi.fn(() => ({ data: [{ date: "2026-05-02", total: 4 }] }));
  mockApi({
    "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
    "GET /api/live": { data: [{ ...call, id: "console-test" }] },
    "GET /api/dashboard": dashboard,
  });
  const { user, unmount } = openPage("#dashboard");
  expect(await screen.findByText("うち AI 会話テスト 1 件")).toBeVisible();
  expect(
    screen.getByRole("link", { name: "ライブ監視を開く" }),
  ).toHaveAttribute("href", "#live");
  const stream = TestEventSource.connections[0];
  act(() => stream.update(call.id, call));
  expect(await screen.findByText("2 件")).toBeVisible();
  await waitFor(() => expect(dashboard).toHaveBeenCalledTimes(2));
  await user.click(screen.getByText("今日"));
  expect(screen.getByText("2 件")).toBeVisible();
  act(() => stream.update("console-test", null));
  expect(await screen.findByText("1 件")).toBeVisible();
  expect(screen.queryByText(/うち AI 会話テスト/)).toBeNull();
  expect(dashboard).toHaveBeenCalledTimes(2);
  act(() => stream.update(call.id, null));
  await waitFor(() => expect(dashboard).toHaveBeenCalledTimes(3));
  unmount();
  expect(stream.close).toHaveBeenCalledOnce();
});

it("ダッシュボードの期間を切り替えてAI応答した通話だけで率と時間を計算する", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
    "GET /api/live": { data: [] },
    "GET /api/dashboard": {
      data: [
        {
          date: "2026-05-01",
          total: 6,
          handled: 3,
          completed: 2,
          transferred: 1,
          seconds: 210,
          blocked: 2,
          closed: 1,
        },
        {
          date: "2026-05-02",
          total: 1,
          handled: 1,
          completed: 1,
          transferred: 0,
          seconds: 30,
        },
      ],
    },
  });
  const { user } = openPage("#dashboard");
  expect(await screen.findByText("75.0%")).toBeVisible();
  expect(screen.getByText("25.0%")).toBeVisible();
  expect(screen.getByText("1分0秒")).toBeVisible();
  await user.click(screen.getByText("今日"));
  expect(screen.getByText("100.0%")).toBeVisible();
  expect(screen.getByText("0分30秒")).toBeVisible();
});

it("許可・拒否番号と単日の休業案内を設定して公開する", async () => {
  const save = vi.fn();
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/settings": { data: publication },
    "PUT /api/settings": (config) => {
      const settings = JSON.parse(config.data).settings;
      save(settings);
      return { data: { ...publication, id: "new", settings } };
    },
  });
  const { user } = openPage("#settings");
  await user.type(
    await screen.findByLabelText("許可リスト"),
    "09012345678{enter}",
  );
  await user.type(screen.getByLabelText("拒否リスト"), "0311112222");
  await user.click(screen.getByText("休業日を追加"));
  await user.type(screen.getByLabelText("休業開始日"), "2026-05-03");
  await user.type(screen.getByLabelText("休業中の案内"), "本日は休業です。");
  await user.click(screen.getByText("公開する"));
  await waitFor(() =>
    expect(save).toHaveBeenCalledWith(
      expect.objectContaining({
        allowedNumbers: ["09012345678"],
        blockedNumbers: ["0311112222"],
        closures: [
          {
            start: "2026-05-03",
            end: "2026-05-03",
            message: "本日は休業です。",
          },
        ],
      }),
    ),
  );
});

it("通話から質問と応答を取り込み、明示的に公開するまで送信しない", async () => {
  const publish = vi.fn();
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/calls": { data: { total: 1, items: [call] } },
    ["GET /api/calls/" + call.id]: {
      data: {
        ...call,
        ended,
        recordingReady: true,
        transcripts: [
          {
            segment: "a",
            speaker: "caller",
            text: "営業時間は？",
            at: started,
            until: started,
          },
          {
            segment: "a",
            speaker: "assistant",
            text: "平日9時からです。",
            at: ended,
            until: ended,
          },
        ],
      },
    },
    "GET /api/settings": { data: publication },
    "PUT /api/settings": (config) => {
      const body = JSON.parse(config.data);
      publish(body);
      return { data: { ...publication, id: "v2", settings: body.settings } };
    },
  });
  const { user } = openPage("#history");
  await user.click(await screen.findByText("開く"));
  await user.click(await screen.findByText("ナレッジ化支援"));
  await user.click(screen.getByText("ナレッジの下書きを作成"));
  expect(await screen.findByLabelText(/質問（必須/)).toHaveValue(
    "営業時間は？",
  );
  expect(screen.getByLabelText(/回答（必須/)).toHaveValue("平日9時からです。");
  await user.type(screen.getByLabelText(/ID（必須/), "hours");
  await user.click(screen.getByText("下書きに反映"));
  expect(publish).not.toHaveBeenCalled();
  await user.click(screen.getByText("公開する"));
  await waitFor(() => expect(publish).toHaveBeenCalledOnce());
  expect(publish.mock.calls[0][0].settings.knowledgeCsv).toContain(
    "hours,,営業時間は？,平日9時からです。",
  );
  expect(screen.queryByLabelText(/質問（必須/)).toBeNull();
});

it("編集者だけが監査画面で操作と拒否結果を確認できる", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "編集者", canEdit: true } },
    "GET /api/audit": {
      data: [
        {
          id: "op",
          at: started,
          actor: "閲覧者",
          action: "Publish",
          status: 403,
        },
      ],
    },
  });
  openPage("#audit");
  expect(await screen.findByText("設定公開")).toBeVisible();
  expect(screen.getByText("拒否 (403)")).toBeVisible();
});
it("閲覧者が監査画面を直接開いても監査 API を要求しない", async () => {
  mockApi({
    "GET /api/identity": { data: { name: "閲覧者", canEdit: false } },
  });
  openPage("#audit");
  expect(await screen.findByRole("alert")).toHaveTextContent("編集権限");
  expect(request).toHaveBeenCalledTimes(1);
});

it("業務機能設定で対応案件と折り返しを有効化する", async () => {
  const initial = {
    version: 0,
    features: [],
    languages: [],
    delayMinutes: 30,
    repeatHours: 24,
    department: "",
    departmentEmails: {},
    rubric: "",
    supervisor: "",
  };
  const save = vi.fn();
  mockApi({
    "GET /api/identity": { data: { name: "担当者", canEdit: true } },
    "GET /api/settings": { data: publication },
    "GET /api/center": { data: initial },
    "PUT /api/center": (config) => {
      const value = JSON.parse(config.data);
      save(value);
      return { data: { ...value, version: 1 } };
    },
  });
  const { user } = openPage("#center");
  await user.click(await screen.findByRole("checkbox", { name: "対応案件" }));
  await user.click(screen.getByRole("checkbox", { name: "折り返しを登録" }));
  await user.click(screen.getByRole("button", { name: "保存する" }));
  expect(await screen.findByText("保存しました。")).toBeVisible();
  expect(save).toHaveBeenCalledWith(
    expect.objectContaining({ features: ["cases", "callback"] }),
  );
});
