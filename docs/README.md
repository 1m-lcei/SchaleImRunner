# SchaleImRunner ドキュメント

SchaleImRunner は、5×9の盤面に隠された備品を発見・回収する戦略を、同じ配置で比較する .NET 11 CLI である。seedを指定して合法な完成配置から盤面を抽選し、全回収までの開封回数と実行時間を記録する。

比較の前提は、初回命中で備品の種類と全占有マスが分かること、回収には全マスの開封が必要なこと、配置が途中で変わらないことである。この仮定の下では、総消費は「備品の総面積 + 空振り数」になる。実ゲームの報酬効率や早期の周回更新は評価対象に含めない。

## 目的から読む

| やりたいこと | 読む文書 |
| --- | --- |
| ビルドして戦略を比較する | [ランナーと検証](VALIDATION_PROGRAM.md) |
| 対象の盤面構成を選ぶ | [プリセットと出典](PRESET_CATALOG.md) |
| 結果の平均・ばらつき・終盤の負担を読む | [評価と比較](EVALUATION.md) |
| 保存結果を再開・検証する | [保存形式と再現性](RUN_FORMAT.md) |
| 予備・主検証を実行し、分析用データを取り出す | [検証計画](VALIDATION_PLAN.md) → [結果の出力](RESULT_EXPORT.md) |
| ゲームの前提と観測を理解する | [ゲームモデル](GAME_MODEL.md) |
| 戦略の定義や共通規則を理解する | [戦略モデル](STRATEGY_MODEL.md) → [共通定義](strategies/COMMON.md) |
| 個別の戦略を調べる | [戦略カタログ](strategies/README.md) |
| 実装の数値精度と同点処理を調べる | [ランナーの方策と数値計算](RUNNER_POLICIES.md) → [整数幅の根拠](NUMERIC_BOUNDS.md) |

## 文書の対象範囲

CLI は7構成と8戦略を実装し、そのうち7戦略を既定で実行する。プリセット資料には出典を含む23構成、戦略カタログには未実装の数学的な方策や戦略族も載せている。掲載されているIDすべてをCLIに指定できるわけではない。

ゲームモデルは盤面・観測・費用の前提を、戦略カタログはその前提における選択規則を定める。実行結果を解釈するときは、ランナーが使う数値規則も確認する。特にL06・L08の混合精度評価は、カタログの厳密式と異なる選択をする場合がある。

## 実装を読む

| 領域 | 主な責務 |
| --- | --- |
| [Model](../src/SchaleImRunner/Model/) | 盤面、プリセット、公開状態 |
| [Inference](../src/SchaleImRunner/Inference/) | 整合配置の計数、候補の支持、観測分岐、盤面抽選 |
| [Policies](../src/SchaleImRunner/Policies/) | 行動選択、継続探索、定跡 |
| [Execution](../src/SchaleImRunner/Execution/) | 実行計画、並列実行、再生検証、集計 |
| [Storage](../src/SchaleImRunner/Storage/) | 盤面・履歴・結果の永続化 |
| [Cuda](../src/SchaleImRunner/Cuda/) | GPUでの計数・観測評価 |

CLI の入口は [RunnerCommands.cs](../src/SchaleImRunner/RunnerCommands.cs)、確認用のコードは[単体テスト](../tests/SchaleImRunner.Tests/)と[複数の実行条件を照合する受入テスト](../tests/SchaleImRunner.Acceptance/)にある。
