# ContextRelay for Visual Studio — 設計要約

この文書は [docs/plan.md](plan.md) 全体の日本語訳ではなく、Issue [#184](https://github.com/kkamegawa/ContextRelayVS/issues/184) と Issue [#223](https://github.com/kkamegawa/ContextRelayVS/issues/223) に関する設計の要約と補足です。

## 製品方針

Visual Studio 版は、VS Code 版と同じスラッシュコマンド、チャット、添付コンテキスト、ハンドオフ文書、共有ストアの動作を提供します。ライセンスは MIT です。

## `/ask` とチャット

- `/ask` はピン留めスニペット、保留中のローカル添付、設定で有効にした保存済みアクティブ エディターを明示的コンテキストとして使用します。
- 利用可能な明示的コンテキストがない `/ask` は実行せず、通常のチャットはコンテキストなしでも実行できます。
- 添付数は `ChatMaxAttachedFiles` で制限し、既定値は 5、0 は添付なしです。
- 送信対象の保留中添付はリクエスト送信時に画面上の保留キューから外します。応答生成中に追加したファイルは次のリクエスト用として保留し、送信中のファイルは添付上限の枠を使用しません。
- `ChatAttachActiveEditor` の既定値は false、`ChatStreamResponses` の既定値は true です。
- スラッシュコマンドなしの通常チャットも `/ask` と同じコンテキスト選択を使います。違いは、明示的コンテキストが無い場合でも実行を許す点だけです。
- 添付の優先順位は `#file` メンション → 保留中の添付 → アクティブ エディターで、正規化したパスで重複を除き、`ChatMaxAttachedFiles` で打ち切ります。`/workiq` は従来どおり `FileMentionResolver.MaxFileMentions` を使います。
- アクティブ エディターは保存済み内容のみを読み、選択範囲がある場合はその行だけを添付します。未保存の編集があるバッファーでは行番号が保存済みファイルと一致しないため、選択を無視します。
- 明示的コンテキストを含む要求では、`ChatContextPayloadBuilder.GroundingInstructionText` を送信メッセージに付加し、`CopilotWebContext.IsWebEnabled` を `false` にして Web 結果ではなく添付とピン留めを主情報源にします。明示的コンテキストが無い要求にはどちらも適用しません。
- コンポーザーの主ボタンは 1 つのままで、生成中はラベルと動作が停止に切り替わります。ボタンを入れ替えないためキーボード フォーカスを維持します。停止した要求はキャンセルとして報告します。継続要求は常に手動です。
- 直近の検索要約はあれば `additionalContext` に参考情報として追加しますが、グラウンディング コンテキストではなく、`/ask` の判定も Web コンテキストの無効化も行いません。
- `/ask` は Copilot トークン取得の前にペイロードを組み立てて検証するため、明示的コンテキストがない要求は認証やネットワーク処理なしにローカルで拒否します。

## Options と共有設定

Tools > Options > ContextRelay > General の `Chat` カテゴリで次を設定できます。

| 設定 | 既定値 | 内容 |
|---|---:|---|
| `ChatMaxAttachedFiles` | 5 | 1回のチャットに添付できるファイル数。負数は0として扱う |
| `ChatAttachActiveEditor` | false | 保存済みの対象アクティブ エディターを自動添付 |
| `ChatStreamResponses` | true | 応答を受信中に表示 |

設定は `%AppData%\ContextRelay\settings.json` に既存項目と同じ JSON オブジェクトとして保存します。新しい項目がない既存ファイルは上記の既定値で読み込むため、既存設定との互換性を維持します。

## UI 言語

- Options ページまたはツール ウィンドウの言語切り替えで指定した明示的な英語・日本語は、共有設定の値として正規化して適用します。
- `auto` では、インプロセス パッケージが Visual Studio シェルから表示言語を取得し、セッション内のブローカー サービスを通じてアウトオブプロセスのツール ウィンドウへ渡します。拡張機能プロセスや Windows のスレッド カルチャは判定に使用しません。
- Visual Studio の表示言語が未対応、または取得できない場合は英語へフォールバックします。言語解決は初期ツール ウィンドウの ViewModel 作成前に完了します。
- Options の UI language は自由入力ではなく固定のドロップダウンで、サポートする言語 `Auto (follow Visual Studio)`（`auto`）、`English (en)`（`en`）、`日本語 (ja)`（`ja`）から選択します。保存値は `auto` / `en` / `ja` で、既定は `auto` です。明示的な選択が常に優先されるため、保存済みの `en` / `ja` は `Auto` に戻すまで Visual Studio の表示言語より優先されます。
- Options のラベルも同じ Visual Studio の表示言語を使用し、設定変更時はプロパティ ディスクリプターを更新します。Options で保存した言語は、アウトオブプロセスのホストが共有設定ファイルを監視して開いたままのツール ウィンドウへ反映します（`auto` ではホストのロケールを含めて言語状態を再読み込みし、ウィンドウを開き直さずに ViewModel を更新します）。この監視の調停ロジック（再読み込み中に届いた保存を取りこぼさないこと、失敗した再読み込みを打ち切らずバックオフしながら再試行すること）は、ホストに直接書かず、単体テスト可能な小さな `ReloadCoalescer` 型に切り出しています。開いたままのコマンド・ファイル メンションのサジェスト ポップアップも新しい言語で再構築します。言語変更だけではクエリ文字列は変わらないため、選択中の行は言語に依存しないコマンド トークンまたはファイル トークンで同定して維持します。画面に表示中のステータス文言（件数などの結果メッセージ）は、引数を持たない固定のステータス リソースから生成されたものに限り新しい言語で再構築します。件数や例外メッセージを含む文言は、誤った表示を避けるためそのまま維持します。ホストのロケール取得が失敗した場合は、一定のクールダウン期間は英語にフォールバックし、以降の設定読み込みのたびにブローカーとそのタイムアウトへ再試行することはしません。パッケージが応答しない状態が続いても、通常の検索・チャット・ファイル・ハンドオフ操作が繰り返し遅延しないようにするためです。この比較のために共有設定ファイルを読み込む際は、正当な既定値（保存中の同時書き込みや壊れた内容など）を読み込み失敗と区別できる API を使います。読み込みに失敗した場合は再読み込みの失敗として扱い、バックオフしながら再試行します。既定値との比較がたまたま現在の言語と一致してしまい、実際の保存が見過ごされることを防ぐためです。Visual Studio の表示言語自体は共有ユーザー設定には保存しません。

## SharePoint Embedded 検索（Issue #223）

詳細は [plan.md §6.1](plan.md#61-sharepoint-embedded-retrieval)、[ADR 0001](adr/0001-sharepoint-embedded-retrieval_ja.md)、[ADR 0002](adr/0002-shared-store-schema-v2_ja.md) を参照してください。

- オプトイン方式の `/embedded <自然文>` で、設定済みの container type のコンテンツを Copilot Retrieval API（`dataSource: sharePointEmbedded`）から直接取得します。`/all` には含めず、他の検索元へフォールバックしません。データソースと従量課金は preview です。
- 有効になるのは、`EmbeddedEnabled` が true で、クラウドが Global で、有効で妥当な検索元（`Name`、`ContainerTypeId`、`Enabled`）が 1 件以上あるときだけです。
- 有効条件、検索元の選択、trim 後に 1〜1500 文字のクエリであることを、認証の前に検証します。件数は `MaxResults` を 1〜25 に丸めて使います。
- トークンは delegated `FileStorageContainer.Selected` 用の専用トークン（`GetEmbeddedAccessTokenAsync`）です。共有の Graph トークンには加えないため、同意が足りなくても失敗するのは `/embedded` だけです。
- 400/401/403/404/429 はそれぞれ具体的に案内します。0 件は、200 応答で `retrievalHits` が空の場合だけ報告します。
- キャッシュはメモリのみで、アカウント、クラウドとエンドポイント、container type、件数、クエリで分離します。認証や設定が変わると破棄し、世代番号で古い応答を捨てます。
- ピン留めした抽出文は、チャットの `additionalContext`、Ask プロンプト、ハンドオフ文書にテキストで含めます。Work IQ には送りません。
- 共有ストアは `sharepoint-embedded` を加えて schema バージョン 2 に上げます。移行は行わず、バージョン 1 のピン留め、チャット履歴、ハンドオフのインデックスを一度だけ隔離して初期化します。`schema.json` は隔離せず、次にストアへ書き込むときに更新します。

## ツールウィンドウと Options（Issue #223）

詳細は [plan.md §4](plan.md#4-ui)、[plan.md §8](plan.md#8-options-dialogpage)、[ADR 0003](adr/0003-single-column-tool-window-and-markdown_ja.md)、[ADR 0004](adr/0004-shared-settings-updates-and-embedded-options_ja.md) を参照してください。

- ツールウィンドウは単一列の「チャット / 検索結果 / ピン留め」タブ構成です。検索すると検索結果タブに、チャットを送信するとチャットタブに切り替わります。320px でも横スクロールを出しません。
- 入力欄では、Enter で候補または検索元を確定します。どちらも表示されていないときだけ送信します。Shift+Enter で改行し、IME 変換中は送信しません。上下キーなどは候補や検索元の選択を表示している間だけ使います。
- 回答は HTML を無効にした Markdig で解析し、見出し、リスト、引用、コードブロック、表などの選択可能なブロックで表示します。コードブロックと表は折り返して表示し、その上でもホイールで一覧がスクロールします。リンクは検証済みの https だけを回答の下にボタンで並べます。
- Tools > Options > ContextRelay に、WPF の SharePoint Embedded ページを追加します。General ページは英日にローカライズし、分類を整理します。
- `settings.json` に書き込む側はすべて、名前付きミューテックスの下で「読み込み→変更→保存」を行い、他のページやホストの変更を上書きしません。

## 検証

[docs/e2e_checklist.md](e2e_checklist.md) で、Options の保存、添付上限、アクティブ エディター添付、コンテキストなし `/ask` の拒否、ストリーミング切り替えを Visual Studio 2026 18.12 以降の Experimental Instance で確認します。

## 対応環境の変更履歴

- 2026-12-16 — Visual Studio 2022/2026 と .NET 8 の対応を Visual Studio 2026 18.12 以降と Worker/UI の .NET 10 に変更しました。In-process パッケージは .NET Framework 4.8、Core は .NET Standard 2.0 を維持します。指定された .NET と Visual Studio のバージョンに移行し、プロセス境界を維持するための変更です。移行計画の会話で承認されました。
