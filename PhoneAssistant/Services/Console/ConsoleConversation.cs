using System.Diagnostics;
using Azure.Core;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>受電キーのない対話端末で、公開済みの応対設定を音声で試します。</summary>
/// <param name="options">テストモードの判定に使う起動設定。</param>
/// <param name="settings">公開済みのエージェントとナレッジ。</param>
/// <param name="foundry">音声セッションの接続先。</param>
/// <param name="calls">ライブ監視に会話中だけ文字起こしを表示します。</param>
/// <param name="lifetime">シナリオ完了時にホストを終了します。</param>
/// <param name="credential">シナリオ採点時の認証に使います。</param>
/// <param name="clients">シナリオ採点の HTTP 接続。</param>
/// <param name="scenario">指定時は音声デバイスを使わず一度だけ実行します。</param>
internal sealed class ConsoleConversation(PhoneOptions options, SettingsService settings, ILiveConnection foundry, Calls calls, IHostApplicationLifetime lifetime, TokenCredential credential, IHttpClientFactory clients, ConversationScenario? scenario = null) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (scenario is not null)
        {
            try
            {
                // 起動中に停止を要求すると、設定エラーがホスト起動のキャンセルで隠れてしまいます。
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
                await started.Task.WaitAsync(stoppingToken);
                var current = await settings.Current(stoppingToken);
                var publication = current with { Knowledge = SettingsService.ParseKnowledge(current.Settings.KnowledgeCsv) };
                var passed = await scenario.Execute((session, token) => Talk(publication, token, session), stoppingToken);
                Environment.ExitCode = passed ? 0 : 1;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"シナリオ失敗。{error.Message}");
                Environment.ExitCode = 1;
            }
            finally
            {
                lifetime.StopApplication();
            }

            return;
        }

        if (!options.ConsoleMode || Console.IsInputRedirected)
        {
            return;
        }

        var direct = !string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint);
        if (!direct && string.IsNullOrWhiteSpace(options.FoundryProject))
        {
            Console.WriteLine("Phone:FoundryProject または AzureOpenAIEndpoint、LiveModel、ResponsesModel を設定して再起動してください。");
            return;
        }

        var first = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!first)
                {
                    Console.WriteLine("Enter で再試行、Ctrl+C で終了");
                    await WaitForEnter(stoppingToken);
                }

                first = false;
                var publication = await settings.Current(stoppingToken);
                if (string.IsNullOrEmpty(publication.AgentVersion))
                {
                    if (direct)
                    {
                        publication = publication with { Knowledge = SettingsService.ParseKnowledge(publication.Settings.KnowledgeCsv) };
                    }
                    else
                    {
                        Console.WriteLine("初期設定を Foundry に公開して会話を始めるには Y を押してください。他のキーで戻ります。");
                        if (await ReadKey(stoppingToken) != ConsoleKey.Y)
                        {
                            continue;
                        }

                        publication = await settings.Publish(publication.Settings, publication.Id, stoppingToken);
                    }
                }

                await Talk(publication, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (DllNotFoundException) when (!OperatingSystem.IsWindows())
            {
                Console.WriteLine("SDL2 の音声ライブラリをインストールしてください。");
            }
            catch (Exception e)
            {
                Console.WriteLine($"会話テストを終了しました。{e.Message}");
            }
        }
    }

    private static async Task<ConsoleKey> ReadKey(CancellationToken ct)
    {
        while (!Console.KeyAvailable)
        {
            await Task.Delay(100, ct);
        }

        return Console.ReadKey(true).Key;
    }

    private static async Task WaitForEnter(CancellationToken ct)
    {
        while (await ReadKey(ct) != ConsoleKey.Enter)
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    private static async Task Capture(IConsoleAudio audio, JsonSocket socket, AudioRoute input, ConsoleGreeting greeting, CancellationToken ct)
    {
        var frame = new byte[640];
        var silence = Convert.ToBase64String(input.Transform(frame));
        var clock = Stopwatch.StartNew();
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
        {
            while (greeting.Waiting(clock.Elapsed))
            {
                audio.Read(frame);
                await socket.Send(new { type = "session.input_audio.append", audio = silence }, ct);
                if (greeting.Prompt(clock.Elapsed) is { } prompt)
                {
                    await socket.Send(prompt, ct);
                }

                await timer.WaitForNextTickAsync(ct);
            }
        }

        while (!ct.IsCancellationRequested)
        {
            if (audio.Read(frame))
            {
                await socket.Send(new { type = "session.input_audio.append", audio = Convert.ToBase64String(input.Transform(frame)) }, ct);
            }
            else
            {
                await Task.Delay(5, ct);
            }
        }
    }

    private static async Task Listen(Calls.ConsoleSession live, IConsoleAudio audio, JsonSocket socket, AudioRoute output, Publication publication, ConversationTrace trace, ConsoleGreeting greeting, CancellationToken ct)
    {
        var delegation = new Delegations();
        while (await socket.Receive(ct) is { } message)
        {
            trace.Receive(message);
            switch (message.Text("type"))
            {
                case "session.output_audio.delta":
                    var pcm = output.Transform(Convert.FromBase64String(message.Text("delta")));
                    if (pcm.Length > 0)
                    {
                        audio.Play(pcm);
                        greeting.Observe(pcm);
                    }

                    break;
                case "session.input_transcript.delta":
                    live.Transcript(message);
                    break;
                case "session.output_transcript.delta":
                    live.Transcript(message);
                    if (!string.IsNullOrWhiteSpace(message.Text("delta")))
                    {
                        greeting.Observe();
                    }

                    break;
                case "response.event":
                    await trace.Respond(message, delegation, socket, publication, ct);
                    break;
                case "error":
                    throw new InvalidOperationException("AI が音声要求を拒否しました。");
                case "session.closed":
                    return;
            }
        }
    }

    private async Task Talk(Publication publication, CancellationToken ct, ScenarioSession? session = null)
    {
        using var live = calls.BeginConsole(publication);
        if (string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint) &&
            (string.IsNullOrWhiteSpace(options.FoundryProject) || string.IsNullOrEmpty(publication.AgentVersion)))
        {
            throw new InvalidOperationException("AzureOpenAIEndpoint または公開済みの Foundry エージェントが必要です。");
        }

        var script = session?.Script;
        var person = publication.Settings.People.SingleOrDefault(p => p.Enabled && p.Number == script?.Caller.ForwardedFrom);
        var version = person != null && publication.Versions.TryGetValue(person.Number, out var custom) ? custom : publication.AgentVersion;
        using var trace = new ConversationTrace(Console.Out, session);
        var service = string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint) ? "Foundry" : "Azure OpenAI Live";
        trace.Log($"接続開始 {service} Live={options.LiveModel} Responses={options.ResponsesModel} 設定版={publication.Id}");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(20));
        var prompts = SettingsService.Customize(
            SettingsService.ParsePrompts(publication.Settings.PromptsYaml), person, publication.Settings.People.Length > 0);
        if (script != null)
        {
            prompts = prompts with
            {
                AllowTransfer = script.Settings.AllowTransfer ?? person?.AllowTransfer ?? false,
                AllowQa = script.Settings.AllowQa ?? person?.AllowQa ?? (script.Caller.ForwardedFrom != null),
                ScenarioLanguage = script.Language,
            };
            trace.Departments = prompts.AllowTransfer ? publication.Settings.Departments.Where(d => d.Enabled).ToArray() : [];
        }

        var greeting = new ConsoleGreeting(string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint) ? null : prompts.Greeting);
        using var socket = await foundry.Connect(version, prompts, startup.Token);
        var started = await CallRelay.WaitFor(socket, "session.started", startup.Token);
        var format = started.GetProperty("session").GetProperty("audio").GetProperty("format");
        var remote = AudioFormat.Parse(format.Text("type"), format.Integer("rate"), format.Integer("channels", 1));
        var local = new AudioFormat(Codec.Pcm16, 16000, 1);
        using IConsoleAudio? audio = scenario is not null ? null : OperatingSystem.IsWindows() ? new WindowsConsoleAudio() : new ConsoleAudio();
        live.Connected();
        trace.Log($"接続完了 {format.Text("type")} {remote.Rate} Hz");
        if (audio is null)
        {
            await session!.Run(socket, live, publication, trace, remote, prompts.Greeting, ct);
            await new ScenarioEvaluator(options, credential, clients).Evaluate(session, person, ct);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        trace.Log("Enter でマイクとスピーカーを停止します。");
        var input = Capture(audio, socket, new(local, remote), greeting, stop.Token);
        var output = Listen(live, audio, socket, new(remote, local), publication, trace, greeting, stop.Token);
        var end = WaitForEnter(stop.Token);
        var finished = await Task.WhenAny(input, output, end);
        await stop.CancelAsync();
        try
        {
            await Task.WhenAll(input, output, end);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 先に終わった方向に合わせて、反対側の入出力も終了します。
        }
        finally
        {
            trace.Log(finished == end && !ct.IsCancellationRequested ? "会話終了（Enter）" : "会話終了");
        }
    }
}
