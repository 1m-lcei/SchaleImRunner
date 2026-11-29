# 保存形式と再現性

一回の実行計画をrunと呼ぶ。runは、対象構成、戦略、seed、構成当たりの盤面数を固定し、盤面とプレイ履歴を同じディレクトリに保存する。操作方法は[ランナーと検証](VALIDATION_PROGRAM.md)、集計値の意味は[評価と比較](EVALUATION.md)を参照する。

## 計画と意味の識別

`plan.json`（`schaleim-run-plan/v1`）は、run ID、root seed、構成の寸法・個数・種類順、戦略集合、構成当たり件数、SemanticIdを保持する。正準UTF-8バイト列のSHA-256をplan identityとする。同じseedでもrun IDが異なれば別計画になる。

SemanticIdは、盤面・方策・数値計算の意味を識別する。符号化の版は `schaleim-semantic/v1`。ランナーは `runner-cpu-fma-v1` と、その依存先である `mixed-fma-v1` を含める。独立参照計算の `exact-reference-v1` とは区別する。各方策の定義版と精度は[ランナーの方策と数値計算](RUNNER_POLICIES.md)にまとめる。

CPU/GPUへの配置、worker数、実行順、キャッシュ容量、定跡による計算省略は、方策の意味を変えない。SemanticIdが一致しない保存計画は再開・検証・レポート再出力時に拒否する。SemanticIdはソースcommitやバイナリhashを表さないため、比較記録にはcommit、未コミット変更の有無、SDK/OS、引数、定跡とログも残す。

## 盤面列の再現

盤面抽選は、次の識別子で規定される。

| 項目 | 識別子 |
| --- | --- |
| 生成器 | `typed-frontier-column-rank/v1` |
| 乱数規約 | `sha256-counter128-rejection/v1` |
| domain | `schaleim/boards/v1` |

domainのUTF-8バイト列、root seed（uint64）、構成IDのUTF-8バイト長（int32）とそのバイト列、ordinal（int64）、棄却回数（uint64、初期値0）を順に連結する。整数はすべてリトルエンディアンで符号化する。合法な完成配置が1通りならrankは0。2通り以上なら、この入力のSHA-256の先頭16バイトをリトルエンディアンの符号なし整数として読み、配置数から1を引いた値のビット長だけ下位ビットを残す。候補が配置数未満ならrankとして採用し、それ以外は棄却回数を増やして再計算する。同種個体の交換は同じ配置、備品ごとの区分が異なる配置は別配置として数える。

64bitのroot seedを固定したとき、各ordinalの結果は決定的である。棄却法は、一様な候補を範囲内の一様なrankへ写す。ここでの候補にはSHA-256の出力を疑似乱数として使う。worker番号、戦略ID、完了順、時刻は盤面seedに含めない。同じ構成・seed・ordinalと生成規約なら同じ盤面を再現する。実装済みの戦略はすべて決定的であり、戦略用の乱数は消費しない。

`typed-frontier-column-rank/v1` は左の列から順に、各列を上から下へ走査する。各マスで、その位置から新たな備品を置かずに進む分岐を最初に数える。次に、その位置を起点とする配置を種類番号、同じ種類では占有マスク（bit `9 × 行 + 列`）の数値の昇順に数える。完成可能な各分岐に、その先の合法配置数に等しい連続した rank を0から順に割り当てる。

## 保存ファイル

| ファイル | 内容 |
| --- | --- |
| `plan.json` | 固定した対象・seed・意味ID・run ID |
| `boards.bin` | ordinal、rank、種類付き配置、record hash、commit鎖 |
| `events.bin` | 開始、中断したゲームの再開、開封、観測、回収、状態・記憶hash、終端、停止履歴 |
| `result-<journal commit hash>.json` | 確定時点の盤面別結果、試行、時間、plan・board・journalのhash |
| `report.json` / `report.md` | 完了runの集計と閲覧用要約 |
| `report.provisional-<segment>.json` / `.md` | 未完了区間の暫定集計 |
| `report.saved-<hash>.json` / `.md` | 保存済みの暫定結果から再出力した集計 |
| `report.recovered-<hash>.json` / `.md` | 完走時の集計が残り、盤面別結果を履歴から復元した場合の再集計 |
| `run.lock` | 同一出力先の排他 |
| `.tail-*` | 再開・検証時に保全する未確定の末尾 |

`report.json` の形式は `schaleim-run-report/v1`。plan identity、SemanticId、盤面・journalのcommit hash、logical digest、状態・停止理由、予定・完了件数、過去の失敗件数を含む。未完了結果には `provisional: true` を付ける。

## 確定と復旧

盤面とjournalは単一writerで追記し、flush、commit footer、再flush、読戻しを経て確定する。未確定の末尾は別ファイルへ保全して切り離す。確定済み部分の破損、別計画のデータ、rankやordinalの不一致は拒否する。終端が未確定のプレイは再実行する。

盤面別結果の形式は `schaleim-run-results/v1`。payload の SHA-256 を持ち、flush・読戻し・rename 後に公開する。途中結果から試行情報を引き継ぐときは、イベント件数とその時点の commit hash を現在の journal と照合する。結果ファイルが欠けていれば、`resume` の履歴再生で復旧する。

完走時の `report.json` が残っている場合は、盤面・履歴の識別子、完了件数、消費など再現できる値を照合し、元の JSON・Markdown を保存する。復元結果は `report.recovered-<hash>.*` に出力し、復元できない試行時間は欠測とする。元の所要時間は当時の計測値としてのみ読める。盤面ファイルの作成前またはヘッダーの書込み中に停止した場合は、[盤面準備中に停止した場合](VALIDATION_PROGRAM.md#盤面準備中に停止した場合)を参照する。

| 操作 | 確認・実行する内容 |
| --- | --- |
| `resume` | 保存計画と確定履歴を読み、公開状態・記憶・hashを照合して未完了プレイを続ける |
| `verify` | 定跡に収録された手も通常の方策で数値再計算し、行動・候補集合と保存済み盤面結果を照合する。プレイは進めない |
| `report` | 現行のSemanticId、保存計画、盤面別結果を照合してJSONとMarkdownを再出力する。盤面生成・履歴再生・GPU初期化は行わない |

通常の履歴再生では、L06・L15の記憶も含めて全世代を照合するが、L15の計画再構築を除いて選択の数値再計算を省く。`verify` でも未確定末尾の保全などの書込みは生じ得る。`report` の成功は再出力の成功を示し、runの完了やjournalの再検証を示さない。既存の結果・reportと内容が異なる再出力は、上書きせず拒否する。

通常実行は盤面別結果を実行中に集計し、レポート作成のための最終全イベント再生を行わない。

## 終了状態

| 状態 | 条件 | CLI終了コード |
| --- | --- | ---: |
| `Succeeded` | 全予定ゲームの終端が確定し、既存履歴の再生検証と、owner・追跡所有領域の解放が完了 | 0 |
| `Incomplete` | 取消、期限、実際の割当失敗、明示的な診断上限などで未完了 | 2 |
| `Failed` | 不変条件違反、破損、未知のdevice障害など | 1 |

欠測を成功や0消費として補わない。再開後に完走しても過去の停止履歴は保持する。OSによる強制終了、電源断、実際のdevice reset、メモリ枯渇時の正常な保存までは保証しない。
