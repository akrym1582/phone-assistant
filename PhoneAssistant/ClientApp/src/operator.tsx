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
import { openAudio } from "./operator-audio";
import type { AudioSession } from "./operator-audio";
import {
  emptyCaptions,
  OperatorMonitor,
  updateCaptions,
} from "./operator-monitor";
import { Button } from "./components/ui/button";

type Invitation = {
  id: string;
  department: string;
  purpose: string;
  expires: string;
};

type Profile = { id: string; departments: string[] };

export function OperatorPage() {
  const { data: center } = useCenter();
  const [attempt, setAttempt] = useState("");
  const [profile, setProfile] = useState<Profile>();
  const [waiting, setWaiting] = useState(false);
  const [working, setWorking] = useState(false);
  const [active, setActive] = useState<AudioSession | null>(null);
  const [muted, setMuted] = useState(false);
  const [captions, setCaptions] = useState(emptyCaptions);
  const mutedRef = useRef(false);
  const [invites, setInvites] = useState<Invitation[]>([]);
  const [message, setMessage] = useState("");
  const hubRef = useRef<HubConnection | null>(null);
  const audioRef = useRef<AudioSession | null>(null);
  const socketRef = useRef<WebSocket | null>(null);
  const wantedRef = useRef(false);

  useEffect(() => {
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
        if (mounted) setProfile(data);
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
      wantedRef.current = false;
      setWaiting(false);
      setProfile(undefined);
      setInvites([]);
      if (!socketRef.current) {
        audioRef.current?.close();
        audioRef.current = null;
      }
      setMessage("接続を復旧しています。復旧後に待機を再開してください。");
    });
    connection.onreconnected(() => void readProfile());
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
      wantedRef.current = false;
      hubRef.current = null;
      socketRef.current?.close();
      socketRef.current = null;
      audioRef.current?.close();
      audioRef.current = null;
      void connection.stop();
    };
  }, []);

  async function changeWaiting(enabled: boolean) {
    const connection = hubRef.current;
    if (!connection) return;
    wantedRef.current = enabled;
    setWorking(true);
    setMessage("");
    try {
      if (enabled && !audioRef.current) {
        const session = await openAudio();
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
    } catch {
      wantedRef.current = false;
      setWaiting(false);
      setMessage(
        "待機できませんでした。マイクの許可と接続を確認してください。",
      );
    } finally {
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

      const url = new URL(
        "/operator/audio/" + encodeURIComponent(invite.id),
        location.origin,
      );
      url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
      const wire = new WebSocket(url);
      wire.binaryType = "arraybuffer";
      socketRef.current = wire;
      setCaptions(emptyCaptions);
      wire.onopen = () => wire.send(ticket);
      let connected = false;
      wire.onmessage = (event: MessageEvent<ArrayBuffer | string>) => {
        if (socketRef.current !== wire) return;
        if (typeof event.data === "string") {
          try {
            const payload: unknown = JSON.parse(event.data);
            setCaptions((previous) => updateCaptions(previous, payload));
          } catch {
            // 通話音声には影響させず、読めない字幕を無視します。
          }
          return;
        }
        if (
          event.data instanceof ArrayBuffer &&
          event.data.byteLength === 320
        ) {
          if (!connected) {
            connected = true;
            setAttempt(invite.id);
            setActive(session);
          }
          session.node.port.postMessage(event.data, [event.data]);
        }
      };
      session.node.port.onmessage = ({ data }: MessageEvent<ArrayBuffer>) => {
        if (wire.readyState === WebSocket.OPEN && wire.bufferedAmount < 1600) {
          wire.send(mutedRef.current ? new ArrayBuffer(320) : data);
        }
      };
      wire.onclose = () => {
        if (socketRef.current !== wire) return;
        socketRef.current = null;
        session.node.port.onmessage = null;
        session.node.port.postMessage(null);
        setActive(null);
        setCaptions(emptyCaptions);
        session.setMuted(false);
        mutedRef.current = false;
        setMuted(false);
        setMessage("音声接続が終了しました。");
        if (!wantedRef.current) {
          session.close();
          audioRef.current = null;
        }
      };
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
    <section className="panel">
      <p>この画面を開いたまま待機すると、担当部署への着信が届きます。</p>
      {profile && (
        <p>
          登録用 ID <code>{profile.id}</code>{" "}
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
      <label className="check">
        <input
          type="checkbox"
          checked={waiting}
          disabled={working || !profile}
          onChange={(event) => void changeWaiting(event.target.checked)}
        />
        受電待機中
      </label>
      {message && <p role="status">{message}</p>}
      {active ? (
        <div className="operator-call">
          <div className="operator-call-header">
            <h2>通話中</h2>
            <div className="operator-call-actions">
              <Button type="button" aria-pressed={muted} onClick={toggleMute}>
                {muted ? "ミュート解除" : "ミュート"}
              </Button>{" "}
              <Button
                type="button"
                onClick={() => socketRef.current?.send("end")}
              >
                終話
              </Button>
            </div>
          </div>
          {center?.features.includes("assist") && <Support attempt={attempt} />}
          <OperatorMonitor session={active} captions={captions} />
        </div>
      ) : (
        invites.map((invite) => (
          <div key={invite.id} className="message">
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
