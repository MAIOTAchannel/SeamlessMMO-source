# API documentation tool

C# の `///` コメントから、アセンブリごとのXMLと、プロジェクト全体を
横断できるDocFX HTMLサイトを生成します。BackendとUnityにあるすべての
C#プロジェクト、および非公開型・メンバーも対象です。

名前空間を持たないUnityスクリプトは、左側の
`API Reference > Unity / Global` に表示されます。

## 起動

```cmd
tools\xml-docs\open-docs.bat
```

ローカルHTTPサーバーを起動して `http://localhost:8080` を開きます。
起動中はコード変更を監視し、XMLとHTMLを自動更新します。
終了するにはコマンド画面で `Ctrl+C` を押します。

- XML: `tools/xml-docs/generated/`
- HTML: `tools/xml-docs/site/`

`generate-xml-docs.ps1` と `watch-and-serve.ps1` は
`open-docs.bat` が内部で使用する実装ファイルです。
