# 検証済み結果の出力

検証に使うソースコミットを checkout し、同じ Release DLL で定跡照合、予備検証、主検証を実行する。Git、Python 3.11 以上、.NET 11 SDK と .NET 11 ランタイム、[対応する CUDA 環境](CUDA.md)を使う。PowerShell の例はリポジトリのルートで実行する。Python を uv で管理している場合は `$python = (uv python find)` を使える。

```powershell
$python = "python"
& $python scripts/public_results.py books
if ($LASTEXITCODE -ne 0) { throw "定跡照合失敗" }
```

`books` は HEAD の Git archive から一度だけ `dotnet publish -c Release` を行い、その DLL の `verify-books` で同梱28冊を数値再生成・照合する。入力全冊について名前とファイル SHA-256 が manifest と一致すること、28件すべての照合成功ログが出たことを確認する。実行用 DLL、依存ファイル、定跡、検証ログとそのハッシュを `artifacts/public-results/build-<commit>/` に保存する。同じコミットの後続の呼び出しはこのビルドを再利用する。ソース変更は先にコミットする。未追跡を含む `results/` 以下の出力はこのチェックから除く。

追試には `provenance.json` の `sourceCommit` を取得する。`sdk` と `nugetPackages` はビルドに使った SDK と NuGet が実際に復元したパッケージ名・版、`invocations` は実行ごとの .NET ランタイム、OS、CPU・GPU、ドライバー、引数を示す。これらを参考に環境を用意し、同じ seed・構成・戦略で得た盤面、消費、論理ダイジェストを比較できる。

## 予備検証・主検証

次の各コマンドの終了コードを確認してから先へ進む。予備検証の実施には明示的な指示が必要である。対象と解析計画は[予備検証と主検証](VALIDATION_PLAN.md)を参照する。

```powershell
& $python scripts/public_results.py run pilot --seed 202611290500 --boards 500
& $python scripts/public_results.py export pilot
# 予備の検証結果を確認してから主検証に進む
& $python scripts/public_results.py run main --seed 2026112910000 --boards 10000
& $python scripts/public_results.py export main
```

7構成、7戦略、`--device cuda --workers 8 --active-games 64 --continuation-roots 2 --process-memory-gib 24 --opening-books data/opening-books/depth4` を指定して実行する。期限は既定で0秒（無期限）。verify は同時進行数を1に固定する。予備・主の公開時はプレイ区間全体と数値照合の両方で実 CUDA 実行数が正であることも確認する。ソースコミット、ビルド記録、manifest の SHA-256 は両パッケージで共通となる。

動作確認には別ラベルで少数の盤面を指定できる。

```powershell
& $python scripts/public_results.py run smoke --seed 1234 --boards 1 --presets PS10 --strategies P01,L08
& $python scripts/public_results.py export smoke --private
```

`--private` は完成パッケージの出力先を `artifacts/public-results/<label>/package/` にする。公開先 `results/` を選べるラベルは `pilot` と `main` のみで、構成・戦略・件数・seed も固定している。

## 中断と再試行

各ラベルの `run/` に計画・盤面・journal・保存結果を、`segment-00000/` 以降に各呼び出しの stdout、stderr、結果と前後のファイルハッシュを保存する。必要なら `run` / `resume` に `--time-limit-seconds <秒>` を指定する。CLI が終了コード2で中断し、計画と区間の終了記録が保存された場合は、同じソースコミット・ラベルから再開する。

```powershell
& $python scripts/public_results.py resume pilot
```

再開・出力前に全区間の記録順、ビルド識別子、ログ、以前の終了時点と次の開始時点の保存ファイルを照合する。中断前のプレイと再開後のプレイは同じ計画に属する。区間の終了記録や計画が欠けた場合、または `boards.bin` のヘッダーが途中で切れている場合は、プロセスの終了を確認して `artifacts/public-results/<label>/` 全体を退避し、同じソース・ラベル・条件で `run` から取り直す。個別の保存ファイルを取り除くと、記録されたハッシュと一致しなくなる。

`export` が失敗しても元のプレイ区間を保持する。詳細は各 `verify-*/` のログを参照し、入力、ビルド、出力先を確認して同じコマンドを再試行する。プロセスの強制終了で `capture.lock` が残った場合は、対象ラベルを使うラッパーと CLI がどちらも終了したことを確認してからそのロックだけを取り除く。作成済みの公開先への上書きは拒否する。

## 配布パッケージ

`export` は実行時の入力ハッシュを照合してから同じ DLL と定跡を使い、`verify --export-tables <新規ディレクトリ>` で行動選択を再計算する。全プレイの終端と保存済みのゲーム別結果を再生データと照合した後、検証器が開いている盤面 store とゲーム結果から表を書き出す。さらに `report` を実行し保存結果から同じ集計が生成されること、検証の前後で記録済みの盤面・journal・計画・結果・集計が変わっていないことを確認する。

配布前に両 CSV を順に読み、計画と行数・キー順が一致すること、各プレイで `C = A + M` が成立することを確認する。盤面表では rank の範囲、配置の寸法・個数・並び順・重なりも検査する。各行から復元したバイナリレコードの SHA-256 を順に連結して SHA-256 を求め、検証時に盤面 store から得た値と照合する。ログの読み取りには `Event` と固定の構造化フィールドを使う。ゲーム表から構成・戦略ごとの完了数、$C, M, D_2$ の合計、$B_2$ 到達数、到達時の $M_2, W_2^*$ の合計を再計算し、`report.json` と照合する。P01 を含む場合は同じ盤面の $C, M, D_2$ の対応差の件数・平均・標本標準偏差、$C, M$ の差の合計も照合する。P01 を含まない場合は対応件数が0であることを確認する。計画の SemanticId とゲーム表のキー・終端フラグ・`traceHash` から再計算した SHA-256 が集計の `logicalDigest` に一致した場合のみ配布する。

| ファイル | 内容 |
| --- | --- |
| `plan.json` | ランナーが書いた正準バイト列。run ID、root seed、構成順、各種類の高さ・幅・個数、戦略、件数、SemanticId |
| `boards.csv.gz` | `presetIndex,ordinal,rank,placements`。構成と ordinal の昇順に盤面1行 |
| `games.csv.gz` | `presetIndex,ordinal,strategy,calls,misses,b2Reached,m2,w2Star,traceHash`。同じ盤面への各戦略の確定結果1行 |
| `report.json` | `schaleim-public-report/v1`。元集計の識別子・完了数・構成別戦略別のヒストグラム、分布、P01 との対応差。全体および構成別戦略別の試行件数・準備とプレイの時間分布、全区間の段階別時間合計。元の集計ファイルのハッシュは provenance に収録 |
| `provenance.json` | ソースコミット、SDK、実 DLL、ビルド・定跡照合記録、全定跡ファイルと manifest の SHA-256、各呼び出しの指定条件・実行環境・観測カウンター・検証済みイベント数・ログと非公開原本のハッシュ |
| `SHA256SUMS.txt` | 上記5ファイルの配布バイト列に対する SHA-256。CSV は gzip のまま照合する |

両 CSV は UTF-8、改行は LF。共通キー `(presetIndex, ordinal)` はどちらも0始まりであり、`presetIndex` は同梱の `plan.json.presets` の添字である。`rank` は十進の UInt128 なので、表計算ソフトでは文字列として読み込む。`placements` は空白区切りの `種類添字=12桁16進マスク` の列で、各要素が備品1個を表す。種類添字はその構成の `kinds` への0始まりの添字。マスクの bit `9 × 行 + 列` は5行9列の左上から行優先で数える。`games.csv.gz` の戦略名は各構成の集計に現れる順で並び、`plan.strategies` の数値IDと同順である。

`calls` は総消費 $C$、`misses` は空振り数 $M$。`b2Reached=1` の場合のみ `m2` と `w2Star` を持ち、非到達行の両欄は空欄。$D_2$ の各行の寄与は到達時に `w2Star - 2`、非到達時に0とする。構成内で同じ ordinal の異なる戦略を対応付ければ、平均差・分位点・裾平均などを再計算できる。[集計の定義](EVALUATION.md)

`cuda.Executions` はそのプロセスで実行した CUDA 要求数。GPU の一覧とドライバーは取得時点の `nvidia-smi` の列挙結果で、取得できなければ `null`。CPU 型名は取得可能なシステム情報から記録し、各区間の worker 数は `options.workers` に収録する。試行の時間分布はゲーム単位で、キューの待ち時間や保存を含む。一手の評価にかかった時間は個別に計測していない。`bookHits` と `bookMisses` は終了ログに計数がある区間のみ値を持つ。定跡一覧はその実行に渡し、前後でハッシュが一致したカタログを表す。各定跡の利用回数は計測していない。ログの SHA-256 はラッパーが起動したプロセスの出力に対するものである。

各パッケージは次のように照合できる。

```powershell
$dir = "results/pilot"
Get-Content "$dir/SHA256SUMS.txt" | ForEach-Object {
    $hash, $name = $_ -split '  ', 2
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $dir $name)).Hash -ne $hash) { throw $name }
}
```

結果コミットでは、両パッケージとそれらを使った詳細分析を `results/` に追加する。raw journal・生ログ・試行別時間・絶対パスを含むファイルは `artifacts/` で保管する。
