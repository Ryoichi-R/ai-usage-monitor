# Privacy

本アプリはCodex CLIの公式App Serverを子プロセスとして起動し、OpenAIへの利用枠取得を行います。本アプリ自身は認証ファイル、cookie、アクセストークン、更新トークンを読み取り、複製、保存しません。

設定は `%LOCALAPPDATA%\CodexUsageMonitor\settings.json` に保存します。この旧製品名を含むパスは、AI Usage Monitorへの改称後も既存設定を引き継ぐ互換識別子です。複数アカウントでは利用者が付けた表示名、ローカルID、`CODEX_HOME` パス、監視・表示フラグを保存します。利用枠、追加利用額、残高、アカウントemail、認証情報は保存しません。ChatGPTアカウントの重複検出に使う非null emailはprocess内メモリだけで比較し、公開snapshot、画面、ログ、settingsへ渡しません。設定を削除する場合は、アプリ終了後にこのディレクトリをバックアップしてから削除してください。設定画面でアカウントを削除しても `CODEX_HOME` の実フォルダーは削除しません。

Windowsのウィジェット（Avalonia版）は、表示の原因を後から確認できるよう、同じフォルダーの `diagnostics.log` に理由コードと例外の型名・HRESULTだけを書きます（256 KiBを超えると `diagnostics.log.1` へ1世代だけ退避）。例外message、stack trace、画面、使用率、account情報は書きません。
## Claude Code連携

Claude Code連携はopt-inです。既定の自動取得では、本アプリが署名済みの公式Claude CLIを監視アプリ専用の空フォルダーで子プロセスとして起動し、`/usage`だけを送ります。公式CLIが既存subscription認証を使ってAnthropicへ接続しますが、本アプリ自身は認証情報や非公開endpointへ触れません。

CLIのaccessibility画面は、console screen bufferのうち現在のviewport下端から遡る直近最大120行を、列0から最大400列までbounded process memoryで読み、既知の5時間・7日間sectionから使用済み割合とreset時刻だけを抽出します。生画面、抽出値、screenshotをログやディスクへ保存しません。cwd、transcript、repository、session ID、prompt、account情報を外部へ送信しません。

active取得では一時settingsやstatusLine bridgeを作成しません。使用率はディスクへ保存しません。専用作業フォルダーは互換性のため`%LOCALAPPDATA%\CodexUsageMonitor\ClaudeCliWorkspace`を引き続き使用します。Claude Code自身が作るsession stateはAnthropic公式CLIの管理対象であり、本アプリはユーザーの`.claude`配下を削除しません。

active `/usage`観測とpassive statusLine観測はprocess内で別々に保持しますが、どちらの使用率、raw payload、生画面、account情報もディスクへ保存しません。この変更による新しいdata収集はありません。

## macOS版

macOS版も、上記と同じく認証情報・使用率・生画面・account情報をディスクへ保存しません。保存先と、macOS版だけが行う処理は次のとおりです。

- 設定と状態: `~/Library/Application Support/AiUsageMonitor/`（`settings.json`、多重起動防止の`instance.lock`、Claude CLI専用の空フォルダー`ClaudeCliWorkspace`）。ログイン時の自動起動を有効にした場合だけ、`~/Library/LaunchAgents/io.github.ryoichi-r.ai-usage-monitor.plist`を作ります。
- 診断ログ: `~/Library/Logs/AiUsageMonitor/diagnostic.log`。理由コードと例外の型名だけを書き、例外messageや画面・利用値は書きません。
- 子プロセスの後始末記録: `ProcessSessions/`へ、起動したCLIとその子孫のプロセスIDと起動時刻、および追跡用のランダムな識別子だけを書きます。アプリとhelperが同時に異常終了した場合に、次回起動時に同じプロセスだけを終了するためのもので、回収後に削除します。
- 子孫プロセスの追跡: CLIの子孫が監視下から外れたかを調べるため、CLI起動後に始まった同じユーザーのプロセスのうち、親を失ったもの（親がlaunchd）に限り、起動時の引数と環境変数をメモリ上で読み、上記の識別子を含むかだけを比べます。読んだ内容は比較後に消去し、保存・記録しません。
- 子孫の離脱を検出した場合: その回の取得結果を破棄し、`claude-active-quarantine`へ検証済みCLIのversion文字列だけを書きます。再検証が済むまで、そのversionでの自動取得を止めます。
- Claude自動取得: 公式CLIを疑似端末（400桁×120行）で起動し、画面はメモリ上の文字の表へ復元して解析します。起動時の環境変数は固定の許可リストだけで、利用者の設定ファイルは読ませません。製品が起動したCLIが自身を自動更新しないよう、公式の`DISABLE_AUTOUPDATER=1`を渡します。
- statusLine受信: `/private/tmp/aiusage-statusline-<uid>/v1.sock`（親ディレクトリ0700、socket 0600、所有者・種類・接続元ユーザーを検査）で受け取ります。受け取った使用率はメモリだけに保持します。

## 作業状態監視（任意）

設定を有効にし、projectごとの公式hooksを導入した場合だけ、作業開始・入力待ち・停止候補等の最小metadataをWorkStatus/state.jsonとevents/へ保存する。session/turnはhash化し、通知IDと確認状態・受信時刻・順序・providerを保持する。本文、応答、ツール引数は保存せず、transcript、認証ファイル、session JSONLは読まない。hookのstdinは最大4MiBの一時メモリで受け、必要な項目以外を捨てる。

WindowsではClaudeの作業状態表示が有効な場合、終了フックを受信済みのセッションの再開を検知するため、Claudeの設定ディレクトリの `sessions/<PID>.json` を読む。ID・状態・時刻・起動種別・PIDだけを判定に使い、補助判定の結果は画面表示にだけ反映する。WindowsとMacでは、Claude Codeの質問カードを開いたまま中断されたturnを検知するため、AskUserQuestionによる入力待ちがある間だけ同じ`sessions/<PID>.json`を読み、同じ項目だけを使って、そのsessionを中断として作業状態へ保存する。名前・path・会話は読み取り結果に含めず、保存もしない。

Codexの質問カードについては、同じhook入力のtool名・call ID・質問数、およびUserPromptSubmitの構造化回答envelope内のquestionItemIdだけを抽出する。未回答/回答済みの対応付けに使うIDはhash化し、質問文・選択肢・回答内容・通常のprompt本文を保存しない。stdinのJSON全体を一時メモリで解析するが、会話履歴やtranscriptを追加で読み取らない。

接続設定画面で利用者がClaude Codeのprojectを選び「確定完了の条件」を確認した場合だけ、そのprojectの.claude/settings.json・settings.local.json、ユーザーのClaude設定（CLAUDE_CONFIG_DIRが絶対pathならその配下、それ以外は.claude/settings.json）、Claude Codeの管理設定ファイルとmanaged-settings.dを読み取り、hooksのStop定義とenabledPluginsだけを判定に使う。Windowsは管理ポリシーのレジストリキーの存在、Macは構成プロファイルのファイルの存在だけを確認し、値は読まない。判定結果は画面と生成する設定例にだけ反映し、設定内容・permissions・環境変数の値は保存しない。

Windows/Macとも既存data root配下を使用し、PC間同期や外部送信をしない。Desktop由来の判定は祖先PID・実行ファイルpath（MacはPID再利用確認のため起動時刻も使用）だけで行い、コマンドラインや環境変数を読まない。作業状態用error.logは上限1MiBでUTC・型・HResult・入力値やファイル名を含まないstackを記録する。例外message/Dataやraw payloadは記録しない。

表示OFF・再起動では未確認通知を消さず、本人の確認と保存成功後だけ確認済みにする。保存したsession・通知・確認済みIDは最終更新から30日で自動削除する（入力待ち・質問待ちが続いているsessionを除く）。旧版の状態を本人が選択して移行する場合は、旧snapshotをlegacy-backupsへ保持し通知だけを引き継ぐ。[保存と制限](docs/work-status.md)を参照。
