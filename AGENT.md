# プロジェクト固有の方針

- 本体CLI・受入ハーネスの出力には原則 `ZLog*` を使い、Information以下はstdout、Warning以上はstderrへ構造化JSONで出力する。
- 既定コンソール出力は大まかな段階進捗と警告・エラーに限定する。盤面・要求・保存commitごとの詳細ログを通常検証で出力しない。

- このファイルにはプロジェクト固有の事項だけを記載し、一般的な内容は記載しない。
- コミットメッセージは Conventional Commits に従い、`type: summary` または `type(scope): summary` の形式とする。
- C# ファイルを作成・編集した後は、CSharpier の `csharpier format <対象ファイル>` を実行し、整形済みの内容をコミットする。
- 各プリセット500盤面の予備検証は、ユーザーが明示的に指示した場合だけ実施する。通常の変更検証では局面単位の診断と必要な機能受入を使う。
- 検証の標準は同梱定跡とGPU。`run`・`resume`・`verify` では `--opening-books data/opening-books/depth4 --device cuda` を明示する。CLI省略値は変更せず、CPUのみ・定跡なしは比較・診断として明示する。
- `dotnet test` だけでは非テストprojectの受入実行ファイルは更新されない。受入の `--no-build` 実行前に `dotnet build tests/SchaleImRunner.Acceptance -c Release` を行い、対象DLLが本体と同じhashであることを確認する。
