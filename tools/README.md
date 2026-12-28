# tools

開発支援ツールを置くディレクトリです。

## Web control panel

```cmd
tools\control-panel\control-panel.cmd
```

ブラウザーからローカル開発クラスター、Docker Desktop、Raspberry Pi k3s クラスタの起動、停止、状態監視、ログ確認を行います（Legacy / Remote プロファイル対応）。
詳細は [control-panel/README.md](control-panel/README.md) を参照してください。

## Blender house generator

```cmd
blender -b --factory-startup -P tools\blender\house_generator.py -- --batch 12 --out houses
```

中世風の家（窓の開口・木組み・瓦 1 枚ずつ・LOD 付き）を生成し、Unity 用 FBX を一括出力します。
詳細は [blender/README.md](blender/README.md) を参照してください。

## API documentation

```cmd
tools\xml-docs\open-docs.bat
```

C# XMLコメントから統合APIサイトを生成してブラウザーで開きます。
起動中はコード変更を監視し、XMLとHTMLを自動更新します。

詳細は [xml-docs/README.md](xml-docs/README.md) を参照してください。
