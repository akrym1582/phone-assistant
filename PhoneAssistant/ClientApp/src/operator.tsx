import { Handoffs } from "./handoffs";
import { pending } from "./operator-recording";
import { connectOperator } from "./operator-wire";
import { LiveInsights } from "./insights";
import { CallerInfo } from "./cases";
import { useCenter } from "./center";
import { useLiveCalls } from "./use-live-calls";
import type { CallRecord } from "./api/@types";
import axios from "axios";
function Support({ attempt }: { attempt: string }) {
  const { data } = useLiveCalls(
    async () => (await axios.get<CallRecord[]>("/api/live")).data,
  );
  const call = data?.find((c) => c.transfers?.some((t) => t.id === attempt));
  return call ? (
    <>
      <CallerInfo id={call.id} />
      <LiveInsights id={call.id} />
    </>
  ) : null;
}
import { HubConnectionBuilder, HttpTransportType } from "@microsoft/signalr";
import { useEffect, useRef, useState } from "react";
import type { HubConnection } from "@microsoft/signalr";
import { prepareAudio, diagnose, DiagnosticError } from "./operator-preflight";
import type { AudioSession } from "./operator-audio";
import { OperatorMonitor } from "./operator-monitor";
import { Button } from "./components/ui/button";

type Invitation = {
  id: string;
  department: string;
  purpose: string;
  expires: string;
};

type Profile = { enabled: boolean; id: string; departments: string[] };

export function OperatorPage() {
  const { data: center } = useCenter();
  const [attempt, setAttempt] = useState("");
  const [profile, setProfile] = useState<Profile>();
  const [waiting, setWaiting] = useState(false);
  const [working, setWorking] = useState(false);
  const [active, setActive] = useState<AudioSession | null>(null);
  const [muted, setMuted] = useState(false);
  const mutedRef = useRef(false);
  const [invites, setInvites] = useState<Invitation[]>([]);
  const [message, setMessage] = useState("");
  const hubRef = useRef<HubConnection | null>(null);
  const audioRef = useRef<AudioSession | null>(null);
  const socketRef = useRef<ReturnType<typeof connectOperator> | null>(null);
  const wantedRef = useRef(false);
  const probeRef = useRef<AbortController | null>(null);

  useEffect(() => {
    const lifetime = new AbortController();
    const connection = new HubConnectionBuilder()
      .withUrl("/operator/hub", {
        transport: HttpTransportType.WebSockets,
        skipNegotiation: true,
      })
      .withAutomaticReconnect()
      .build();
    hubRef.current = connection;
    let mounted = true;

    async function readProfile() {
      try {
        const data = await connection.invoke<Profile>("Profile");
        if (mounted) {
          setProfile(data);
          void pending(data.id);
        }
      } catch {
        if (mounted) setMessage("受電画面に接続できませんでした。");
      }
    }

    connection.on("Incoming", (invite: Invitation) => {
      if (wantedRef.current) {
        setInvites((current) => [
          ...current.filter((item) => item.id !== invite.id),
          invite,
        ]);
      }
    });
    connection.on("Dismiss", (id: string) => {
      setInvites((current) => current.filter((item) => item.id !== id));
    });
    connection.onreconnecting(() => {
      probeRef.current?.abort();
      setWaiting(false);
      setProfile(undefined);
      setInvites([]);
      setMessage("通知接続を復旧しています。");
    });
    connection.onreconnected(async () => {
      await readProfile();
      if (!mounted || !wantedRef.current || !audioRef.current) return;
      try {
        if (!socketRef.current)
          await diagnose(audioRef.current, lifetime.signal);
        if (!mounted || !wantedRef.current) return;
        const departments = await connection.invoke<string[]>(
          "SetWaiting",
          true,
        );
        if (!mounted || !wantedRef.current) return;
        if (departments.length === 0) throw new Error();
        setWaiting(true);
        setMessage("");
      } catch (error) {
        if (!mounted) return;
        wantedRef.current = false;
        setInvites([]);
        if (!socketRef.current) {
          audioRef.current?.close();
          audioRef.current = null;
        }
        setMessage(
          error instanceof DiagnosticError
            ? error.message
            : "待機を再開できませんでした。部署登録を確認してください。",
        );
      }
    });
    connection.onclose(() => {
      if (mounted) {
        wantedRef.current = false;
        setWaiting(false);
        setProfile(undefined);
        setInvites([]);
        if (!socketRef.current) {
          audioRef.current?.close();
          audioRef.current = null;
        }
        setMessage("通知接続が切断されました。画面を開き直してください。");
      }
    });

    void connection.start().then(readProfile, () => {
      if (mounted) setMessage("受電画面に接続できませんでした。");
    });
    return () => {
      mounted = false;
      lifetime.abort();
      probeRef.current?.abort();
      wantedRef.current = false;
      hubRef.current = null;
      socketRef.current?.close();
      socketRef.current = null;
      audioRef.current?.close();
      audioRef.current = null;
      void connection.stop();
    };
  }, []);

  useEffect(() => {
    const session = audioRef.current;
    if (!waiting || active || !session) return;
    const disconnect = () => {
      if (
        socketRef.current ||
        audioRef.current !== session ||
        session.microphoneAvailable
      )
        return;
      wantedRef.current = false;
      setWaiting(false);
      setInvites([]);
      audioRef.current = null;
      session.close();
      setMessage(
        "マイクが切断されたため待機を解除しました。再接続して診断してください。",
      );
      void hubRef.current
        ?.invoke("SetWaiting", false)
        .catch(() => hubRef.current?.stop());
    };
    if (!session.microphoneAvailable) {
      disconnect();
      return;
    }
    return session.onMicrophoneChange(disconnect);
  }, [waiting, active]);

  async function changeWaiting(enabled: boolean, checkOnly = false) {
    const connection = hubRef.current;
    if (!connection || (checkOnly && socketRef.current)) return;
    wantedRef.current = enabled && !checkOnly;
    setWorking(true);
    setMessage("");
    try {
      if (enabled && !audioRef.current) {
        const controller = new AbortController();
        probeRef.current = controller;
        const session = await prepareAudio(
          controller.signal,
          setMessage,
          checkOnly,
        );
        if (checkOnly) {
          session.close();
          return;
        }
        if (hubRef.current !== connection || !wantedRef.current) {
          session.close();
          return;
        }
        audioRef.current = session;
      }
      const departments = await connection.invoke<string[]>(
        "SetWaiting",
        enabled,
      );
      wantedRef.current = enabled && departments.length > 0;
      setWaiting(wantedRef.current);
      if (enabled && !wantedRef.current)
        setMessage("受電できる部署に登録されていません。");
    } catch (error) {
      wantedRef.current = false;
      setWaiting(false);
      setMessage(
        error instanceof DiagnosticError
          ? error.message
          : "待機できませんでした。通知接続を確認してください。",
      );
    } finally {
      probeRef.current = null;
      if (!wantedRef.current) {
        setInvites([]);
        if (!socketRef.current) {
          audioRef.current?.close();
          audioRef.current = null;
        }
      }
      setWorking(false);
    }
  }

  async function accept(invite: Invitation) {
    const connection = hubRef.current;
    const session = audioRef.current;
    if (!connection || !session || socketRef.current || !wantedRef.current)
      return;
    setWorking(true);
    setMessage("");
    try {
      const ticket = await connection.invoke<string | null>(
        "Accept",
        invite.id,
      );
      setInvites((current) => current.filter((item) => item.id !== invite.id));
      if (!ticket) {
        setMessage("この着信は受付済み、または受付期限を過ぎています。");
        return;
      }
      if (hubRef.current !== connection || audioRef.current !== session) return;

      setMessage("担当者の WebRTC 接続を準備しています。");
      socketRef.current = connectOperator(invite.id, ticket, session, {
        connected() {
          setMessage("");
          setAttempt(invite.id);
          setActive(session);
        },
        notice: setMessage,
        finished() {
          socketRef.current = null;
          setAttempt("");
          setActive(null);
          session.setMuted(false);
          mutedRef.current = false;
          setMuted(false);
          setMessage("音声接続が終了しました。");
          if (!wantedRef.current) {
            session.close();
            audioRef.current = null;
          }
        },
      });
    } catch {
      setMessage("着信に応答できませんでした。");
    } finally {
      setWorking(false);
    }
  }

  function toggleMute() {
    const session = audioRef.current;
    const wire = socketRef.current;
    if (!session || !wire) return;
    mutedRef.current = !mutedRef.current;
    session.setMuted(mutedRef.current);
    setMuted(mutedRef.current);
  }

  return (
    <section className="panel operator-panel stack">
      <p>この画面を開いたまま待機すると、担当部署への着信が届きます。</p>
      {profile && (
        <p className="flex flex-wrap items-center gap-3">
          登録用 ID <code>{profile.id}</code>
          <Button
            type="button"
            variant="ghost"
            onClick={() =>
              void navigator.clipboard.writeText(profile.id).then(
                () => setMessage("登録用 ID をコピーしました。"),
                () =>
                  setMessage(
                    "表示されている登録用 ID を選択してコピーしてください。",
                  ),
              )
            }
          >
            コピー
          </Button>
        </p>
      )}
      {profile?.enabled && !waiting && !active && (
        <>
          <Button
            type="button"
            variant="outline"
            disabled={working || !!attempt}
            onClick={() => void changeWaiting(true, true)}
          >
            接続を診断
          </Button>
          <p>
            待機開始時にもマイクと回線への登録を確認します。発信は行わず、通話中の双方向音声は確認できません。
          </p>
        </>
      )}
      <label className="check">
        <input
          type="checkbox"
          checked={waiting}
          disabled={working || !profile?.enabled}
          onChange={(event) => void changeWaiting(event.target.checked)}
        />
        {profile && !profile.enabled
          ? "WebRTC が無効または未設定のため受電できません"
          : "受電待機中"}
      </label>
      {message && <p role="status">{message}</p>}
      {!active && profile && <Handoffs />}
      {active ? (
        <div className="operator-call">
          <div className="operator-call-header">
            <h2>通話中</h2>
            <div className="operator-call-actions">
              <Button type="button" aria-pressed={muted} onClick={toggleMute}>
                {muted ? "ミュート解除" : "ミュート"}
              </Button>{" "}
              <Button type="button" onClick={() => socketRef.current?.end()}>
                終話
              </Button>
            </div>
          </div>
          <Handoffs key={attempt} attempt={attempt} />
          {center?.features.includes("assist") && <Support attempt={attempt} />}
          <OperatorMonitor session={active} />
        </div>
      ) : (
        invites.map((invite) => (
          <div
            key={invite.id}
            className="space-y-3 border-t border-slate-200 pt-5"
          >
            <p>{invite.department}への着信</p>
            <p>{invite.purpose}</p>
            <Button
              type="button"
              disabled={working}
              onClick={() => void accept(invite)}
            >
              応答
            </Button>
          </div>
        ))
      )}
    </section>
  );
}
