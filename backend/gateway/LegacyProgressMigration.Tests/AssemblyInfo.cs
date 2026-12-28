using Xunit;

// SqliteConnection.ClearAllPools() はプロセス全体（全接続文字列）のプールを対象にする。
// このアセンブリの各テストクラスが Dispose/finally で ClearAllPools() を呼んでおり、
// xUnit の既定動作（テストクラスごとに並列実行）のもとでは、あるクラスが
// ClearAllPools() を呼んだ瞬間に、別クラスが同時に使用中/取得中の SQLite 接続ハンドルが
// 破棄され、ObjectDisposedException が非決定的に発生する
// （例: LegacyGuildReaderTests.Sqlite_AllowsAnEmptyRegistryTableWithGuildProgress の flake）。
// 各 ClearAllPools() を対象パスに限定した ClearPool() へ置き換える方法は、
// プロダクション側（Seamless.LegacyProgress の SQLite reader 群）が生成する接続文字列と
// 完全一致させる必要があり変更範囲が広く壊れやすいため、より確実な対処として
// アセンブリ全体のテスト並列化を無効化し、クラス間の競合そのものをなくす。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
