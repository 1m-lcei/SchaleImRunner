# ランナーと検証

SchaleImRunner は、盤面の生成、戦略の実行、結果の保存・集計を行う .NET 11 CLI である。以下のコマンドはリポジトリのルートで実行する。

## はじめる

.NET 11 SDK と .NET 11 ランタイムを使う。CUDA には Windows、Compute Capability 8.0 以上の NVIDIA GPU、PTX ISA 9.5 対応ドライバーが必要である。[CUDA の動作要件とビルド手順](CUDA.md)を参照する。

```powershell
dotnet build SchaleImRunner.slnx -c Release
dotnet run --project src/SchaleImRunner -c Release -- --help
```

まず、PS10の1盤面をG10で実行する。出力先には新しいrun用ディレクトリを指定する。

```powershell
dotnet run --project src/SchaleImRunner -c Release -- run --directory artifacts/example --seed 1234 --boards 1 --presets PS10 --strategies G10 --opening-books data/opening-books/depth4 --device cuda
```

完了すると、出力先に計画・盤面・履歴・盤面別結果と、`report.json` / `report.md` が保存される。プレイ開始後に期限切れや取消で停止し、履歴を保存できた場合は暫定集計を出す。平均消費、対応差、終盤指標の読み方は[評価と比較](EVALUATION.md)を参照する。

## 対象と標本

CLIで選べる構成は **PS09、PS10、PS11、PS13、PS17、PS18、PS20**。省略時はすべてを実行する。寸法・個数と出典は[プリセットと出典](PRESET_CATALOG.md)にある。

実装済みの戦略は **G07、G10、C06、P01、L06、L08、L15、H11**。既定の選択は `G10,C06,P01,L06,L08,L15,H11` であり、G07は明示的に選ぶ。選択規則・定義版・精度は[ランナーの方策と数値計算](RUNNER_POLICIES.md)にまとめる。

`--boards` は構成当たりの盤面数であり、総プレイ数は「構成数 × 盤面数 × 戦略数」になる。同一構成では全戦略が同じ盤面列を共有する。例えばPS10のG10とP01を1盤面で比べるなら、上の例を `--strategies G10,P01` に変える。

## 実行オプション

`run` の必須引数は次の三つである。

| 引数 | 内容 |
| --- | --- |
| `--directory` | 新しいrunの出力ディレクトリ |
| `--seed` | 符号なし64bit整数のroot seed |
| `--boards` | 構成当たりの盤面数。正の整数 |

選択・資源の引数は次のとおり。`resume` と `verify` は保存計画を使うため、seed・構成・戦略・件数を変更できない。

| 引数 | CLIの既定値 | 適用範囲・意味 |
| --- | --- | --- |
| `--presets` | 上記7構成 | `run` の対象ID。カンマ区切り |
| `--strategies` | 上記7戦略 | `run` の対象ID。カンマ区切り |
| `--device` | `cpu` | `run` / `resume` / `verify`。`cpu` または `cuda` |
| `--opening-books` | 未指定 | `run` / `resume` / `verify`。定跡ディレクトリ |
| `--workers` | 8 | `run` / `resume` / `verify`。CPU worker数、1〜8 |
| `--active-games` | 64 | `run` / `resume`。同時進行ゲーム数、1〜64 |
| `--continuation-roots` | 2 | `run` / `resume` / `verify`。同時に進める継続探索のroot数、正の整数 |
| `--time-limit-seconds` | 0 | `run` / `resume` / `verify`。0は期限なし、1〜4,294,967 はその呼出しの制限時間（秒） |
| `--process-memory-gib` | 24 | 全CLIコマンド。Windowsのプロセスコミット上限、0または1〜24 |

このプロジェクトの検証標準は **同梱定跡 + CUDA + 8 CPU worker** である。CLIの省略値はCPU・定跡なしなので、`run`・`resume`・`verify` では `--opening-books data/opening-books/depth4 --device cuda` を明示する。CPUのみ、定跡なしで比べる場合は、その条件を比較記録に残す。

## 再開・照合・レポートの再出力

```powershell
# 保存された計画の未完了プレイを続ける
dotnet run --project src/SchaleImRunner -c Release -- resume --directory artifacts/example --opening-books data/opening-books/depth4 --device cuda

# 記録済みの行動選択と結果を再計算して照合する
dotnet run --project src/SchaleImRunner -c Release -- verify --directory artifacts/example --opening-books data/opening-books/depth4 --device cuda

# 保存済み盤面結果からレポートだけを再出力する
dotnet run --project src/SchaleImRunner -c Release -- report --directory artifacts/example
```

`verify` はプレイを先へ進めないが、未確定末尾の保全などの書込みは生じ得る。`report` は履歴の検証やGPU初期化を行わない。保存ファイル、復旧条件、意味IDの照合は[保存形式と再現性](RUN_FORMAT.md)を参照する。

`run`・`resume`・`verify` の終了コードは、成功0、失敗1、未完了・取消2である。未完了を0消費や成功として集計しない。

### 盤面準備中に停止した場合

盤面準備中や初回の履歴照合中に期限切れ・取消となった呼出しは暫定集計を作らない。停止理由は CLI の stderr にある `reason`（期限切れは `Deadline`）で確認できる。

- 有効な `plan.json` と `run.lock` だけが残った場合は、同じディレクトリで `resume` を実行する。盤面ファイルが作成され、生成を開始する。
- 有効なヘッダーを持つ `boards.bin` がある場合は、`resume` が確定済みの盤面を確認して続行する。
- 作成中にプロセスが終了し、`boards.bin` が空またはヘッダーを最後まで読み取れない場合は、元のディレクトリ全体を保全する。新しい出力先で同じ seed・構成・戦略・盤面数を指定し、`run` から取り直す。公開検証ラッパーを使った場合は[ラベル単位の再試行手順](RESULT_EXPORT.md#中断と再試行)に従う。

## 定跡

同梱定跡は `data/opening-books/depth4` の7構成×P01/C06/L08/G10、探索深さ4の28冊である。L08は二手節約戦略、G10は適応市松模様戦略に対応する。深さは探索回数で数え、回収は含めない。未掲載状態では同じ方策の通常評価へ戻る。

```powershell
# 内容を再生成して照合する
dotnet run --project src/SchaleImRunner -c Release -- verify-books --directory data/opening-books/depth4

# 別ディレクトリに生成する
dotnet run --project src/SchaleImRunner -c Release -- generate-books --directory artifacts/generated-books --depth 4

# 二手節約戦略・適応市松模様戦略のみ生成
dotnet run --project src/SchaleImRunner -c Release -- generate-books --directory artifacts/generated-books --strategies L08,G10 --depth 4
```

定跡は構成・戦略定義・実行時プロファイル（`Profile`）・深さ・整合性・SHA-256を検査する。L08では、子局面の数値計算に使った `NumericProfile` もSHA-256の対象に含め、読み込み時に現在の値と照合する。この項目がない旧版や値が異なるL08定跡は、現行版の `generate-books --strategies L08` で別ディレクトリに再生成する。

`verify-books` は `manifest.json` があれば、再生成の前に一覧と実ファイルが過不足なく一致すること、深さ・項目数・バイト数・ファイル全体のSHA-256、および合計を照合する。部分セットは対象の `*.book.json` だけを別ディレクトリに置くか、その部分セットに対応するmanifestを添える。全観測分岐を再生成するため、ファイルのhash確認より多くの計算を要する。異なる内容での上書きは拒否する。

定跡は同じ選択の計算を省略するもので、runの意味IDを変えない。使用ファイルのhashはDebug診断、hit/miss数は終了要約に含む。定跡の生成・照合時間はプレイの性能値と分ける。

## ログと資源

コンソールは準備・履歴確認・プレイ開始・終了の進捗と警告・エラーを構造化JSONで出す。Information以下はstdout、Warning以上はstderrへ送る。盤面・要求・保存commitごとの詳細や定跡ごとのDebugログは既定では出さない。

CUDA指定時も、GPU対象外の処理はCPUで実行する。GPU対象のうち計算規模が小さくCPUを選んだ件数は `cudaCpuSelections` に記録する。最初のGPU要求でデバイスを初期化できない場合は理由をstderrへ一度警告する。終了要約では実GPU実行数を `cudaExecutions`、デバイス利用不可と容量拒否によるCPU切替の件数をそれぞれ `cudaUnavailableRequests` と `cudaCapacityRejections` で確認できる。初期化時に利用不可が確定した後は、以降の対象要求をGPU用に再準備せずCPUに戻す。容量拒否には共有カタログの構築失敗で切り替えた要求を各1件として含める。事前の対象外判定でGPUに渡さなかった要求は `cudaUnsupportedRequests` に含めない。未知の実行障害は失敗として扱う。

CPU並列度、同時進行数、継続root数、既定256MiBのキャッシュは計算資源の設定であり、方策の意味を変えない。継続rootの待機中はCPU workerを保持しない。

### メモリと探索の限界

WindowsではJob Objectによるプロセスコミット上限を既定24GiBで適用する。`--process-memory-gib 16` なら16GiB、`0` なら新たな上限を設定しない。1GiBは $2^{30}$ byteであり、物理RAMやGPUメモリの上限ではない。非Windowsと直接呼び出す `RunCoordinator` APIには適用しない。

Windowsで上限の設定に失敗した場合は実行を開始しない。上限はプロセス終了まで有効で、0を指定してもホスト側の制限は解除しない。上限を超える確保はOSが拒否する。メモリ枯渇やOSによる強制終了時の正常な中断・保存までは保証しない。

通常のCPU計数・盤面生成・継続探索・L15計画には、任意の状態数・辺数・バイト数による打切りを設けない。hostやworkerごとのアプリケーション独自のメモリ予算、予定件数に比例する枠の先取り、容量待ちは行わず、OSが確保を許す範囲で処理する。整数・配列・spanの表現限界、record/chunkの形式、hash、精度、overflowは検査する。

低水準APIで明示する診断用上限と、CUDA専用の容量判定は別扱いとなる。診断用の継続DAGしきい値では、同じ方策の厳密再計算へ切り替える。`ReservedBytes` などは追跡対象領域の見積りと解放を示す診断値であり、プロセス全体の物理メモリpeakや処理の入場条件ではない。

## 開発時の確認

通常の変更確認では単体テスト、局面単位の診断、必要な機能受入を使う。各プリセット500盤面の予備検証は、明示的に実施を指示した場合だけ行う。

```powershell
dotnet build SchaleImRunner.slnx -c Release
dotnet test --solution SchaleImRunner.slnx --configuration Release
```

GitHub Actions の Runner checks は Release テストと公開手順の非公開スモーク検証を行う。seed 1234・各8盤面の392ゲームについて、定跡照合、CLI の構造化ログ、CSV と盤面の照合、論理ダイジェストを確認する。GPU のないホストでは CPU への切替を許容する。実機では次の明示テストも別途実行する。

```powershell
dotnet tests/SchaleImRunner.Tests/bin/Release/net11.0/SchaleImRunner.Tests.dll --treenode-filter '/*/*/WindowsProcessLimitTests/*'
dotnet tests/SchaleImRunner.Tests/bin/Release/net11.0/SchaleImRunner.Tests.dll --treenode-filter '/*/*/Cuda*Tests/*' --maximum-parallel-tests 2
```

受入は指定したseedから各構成につき1盤面を生成し、既定の全戦略（G10を含む）で実行する。現在は7構成×7戦略の49ゲームになる。同じ盤面を次の3条件で実行し、各ゲームの論理イベント、レポートの盤面ハッシュ、論理ダイジェスト、集計値が一致することを確認する。

| 実行条件 | 定跡 | 確認内容 |
| --- | --- | --- |
| CPU・8 worker | なし | 全ゲームを実行し、選択を数値再計算して照合する |
| CPU・1 worker | 同梱定跡 | ゲームを逆順に投入し、L06の発見またはL15の順序を保持する空振りを保存した直後に中断する。保存済み履歴から再開し、完走を確認する |
| CUDA・8 worker | 同梱定跡 | CPU条件と比較し、実際のGPU実行件数を記録する |

数値再計算は現在の方策実装を使う。G10の単体テストでは小局面の成立盤面を独立に全列挙し、観測後の厳密確率と選択、網目上界を確認する。

受入実行ファイルは `dotnet test` だけでは更新されない。`--no-build` を使う前に受入をビルドし、次の二つの本体DLLのSHA-256が一致することを確認する。

```powershell
dotnet build tests/SchaleImRunner.Acceptance -c Release
Get-FileHash -Algorithm SHA256 -LiteralPath src/SchaleImRunner/bin/Release/net11.0/SchaleImRunner.dll, tests/SchaleImRunner.Acceptance/bin/Release/net11.0/SchaleImRunner.dll
dotnet run --project tests/SchaleImRunner.Acceptance -c Release --no-build -- --output artifacts/acceptance --seed 1
```

初回は空の出力先を使う。同じビルド・条件・出力先で再実行すると保存済み履歴を読み、CPUの数値照合も再実行する。`--seed` を省略すると新規実行は1、再開時は保存した値を使う。`acceptance-summary.json` のCUDA条件の `CudaExecutions` が正なら実GPUで処理した要求がある。0のときはCPUへの振り分けだけで完了したことを示す。

受入にもWindowsのプロセスコミット上限が適用される。計数型の変更時には[整数幅の根拠](NUMERIC_BOUNDS.md)、個別機能の確認範囲には[テスト](../tests/SchaleImRunner.Tests/)を参照する。
