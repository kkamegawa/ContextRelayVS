# Work IQ 連携

ContextRelay for Visual Studio は `/workiq` スラッシュコマンドを通じて Work IQ Gateway へ問い合わせできます。Work IQ は、メール、会議、ファイル、組織ナレッジなどの Microsoft 365 ワークインテリジェンスに AI でアクセスするための仕組みです。

## 前提条件

- **Microsoft 365 Copilot ライセンス** を持つユーザー
- **Tools > Options > ContextRelay > Authentication** で設定した ContextRelay 用 Entra アプリ登録
- 組織に **Work IQ サービス プリンシパル** がプロビジョニングされていること
- アプリ登録に **`WorkIQAgent.Ask`** 委任アクセス許可が追加され、管理者同意が付与されていること

## テナントで Work IQ を有効化する

### 1. Work IQ サービス プリンシパルをプロビジョニングする

Graph Explorer など、管理者権限で Microsoft Graph を呼び出せるクライアントから、Work IQ サービス プリンシパルを作成します。

```http
POST https://graph.microsoft.com/v1.0/servicePrincipals
Content-Type: application/json

{
  "appId": "fdcc1f02-fc51-4226-8753-f668596af7f7"
}
```

`201 Created` が返れば、テナント内で Work IQ リソースが有効になっています。競合エラーは既に存在することを示す場合があります。

### 2. アプリ登録に `WorkIQAgent.Ask` を追加する

1. **Microsoft Entra 管理センター** を開きます。
2. **アプリの登録** で ContextRelay のアプリを選択します。
3. **API のアクセス許可** > **アクセス許可の追加** > **自分の組織で使用している API** を開きます。
4. **Work IQ** を検索します。
5. 委任アクセス許可 **WorkIQAgent.Ask** を追加します。
6. テナント管理者の同意を付与します。

## `/workiq` の使い方

例:

```text
/workiq Alice からの最近のメールを要約して
/workiq 今日の会議を教えて
/workiq Q3 予算レビューに関する文書を探して
```

連続する `/workiq` は、直前の Work IQ `contextId` を引き継ぎます。会話状態をリセットするには `/clear` または **Clear Chat** を使ってください。

## プロトコル詳細

- エンドポイント: `https://workiq.svc.cloud.microsoft/a2a/`
- プロトコル: JSON-RPC 2.0 `SendMessage`
- 必須ヘッダー: `A2A-Version: 1.0`
- トークン audience: `api://workiq.svc.cloud.microsoft/WorkIQAgent.Ask`

ContextRelay は "today" や "this week" のような時間依存クエリを正しく解釈できるよう、各リクエストにローカルのタイムゾーン情報も付加します。

## 検索元としての Work IQ REST と A2A の評価

`/embedded` の代替プロバイダーとして Work IQ を評価しました。Work IQ プロバイダーは追加していません。

| 選択肢 | 返す内容 | `/embedded` への適合 |
|---|---|---|
| `dataSource: sharePointEmbedded` を指定した Copilot Retrieval API (採用) | 1 つのコンテナー タイプに対する、権限で絞り込まれたテキストの抽出文と参照リンク | 抽出文を書き換えずにプレビュー、ピン留め、グラウンディングに使える |
| Work IQ REST API | Work IQ が組み立てる会話形式の要求と応答 | 合成された回答は生の検索抽出文ではなく、ContextRelay で設定したコンテナー タイプに要求を限定できない |
| Work IQ A2A (`/workiq` で使用) | 結果が合成された返答になる、委任されたエージェント タスク | REST と同じ。Work IQ への質問は引き続き `/workiq` を使う |

ピン留めした SharePoint Embedded のテキストは Work IQ に送信しません。Work IQ MCP と外部エージェントの要件は対象外です。Work IQ が、コンテナー タイプに限定できる、権限で絞り込まれた生の抽出文を提供するようになった場合は見直します。Microsoft の [Work IQ API overview](https://learn.microsoft.com/ja-jp/microsoft-365/copilot/extensibility/work-iq/api-overview) と [ADR 0001](adr/0001-sharepoint-embedded-retrieval_ja.md) を参照してください。

## デバッグ ログ

**Tools > Options > ContextRelay > General** で **Work IQ debug logging** を有効にすると、**ContextRelay Debug** ペインに構造メタデータを書き込みます。

プロンプト本文と応答本文は意図的にログへ残しません。

## トラブルシューティング

| 症状 | 対処 |
|---|---|
| `401 Unauthorized` | 再認証してください。Work IQ トークンの期限切れが考えられます。 |
| `403 Forbidden` | `WorkIQAgent.Ask` の管理者同意と、サインイン ユーザーの Microsoft 365 Copilot ライセンスを確認してください。 |
| 応答が空、または失敗する | 少し待って再試行してください。Work IQ が新規ライセンス ユーザーをまだインデックス中の可能性があります。 |
| `AADSTS65001` / `AADSTS65002` | Work IQ または Graph の管理者同意が不足しています。 |

## 参考情報

- [Work IQ API quickstart](https://learn.microsoft.com/ja-jp/microsoft-365/copilot/extensibility/work-iq-api-quickstart)
- [A2A protocol specification](https://a2a-protocol.org/latest/specification/)
