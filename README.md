# SchaleImRunner

> 「確定オープン」ルールは考慮していません。

備品の発見・回収戦略を同じ盤面で比較する .NET CLI ツールです。

以下は、**面積2**の備品（アイテム）を含む7構成・計70,000盤面で7戦略を比較した結果です (2026-11-29)。

- [本検証データ](results/main/)・[予備検証データ](results/pilot/)・[分析文書](results/main/detailed-analysis.md)

## 使い方

### 必要環境

- .NET 11 SDK
- CUDA 実行: Windows と Compute Capability 8.0 以上の NVIDIA GPU
  - ドライバー要件とカーネルの再生成手順は [CUDA](docs/CUDA.md) を参照

### コマンド

```powershell
dotnet build SchaleImRunner.slnx -c Release
dotnet test --solution SchaleImRunner.slnx --configuration Release
dotnet run --project src/SchaleImRunner -c Release -- --help
```

次の例は PS10 の1盤面を G10 で実行します。出力先には新しいディレクトリを指定します。

```powershell
dotnet run --project src/SchaleImRunner -c Release -- run --directory artifacts/example --seed 1234 --boards 1 --presets PS10 --strategies G10 --opening-books data/opening-books/depth4 --device cuda
```

実行例、保存と再開、定跡、出力形式は[ランナーと検証](docs/VALIDATION_PROGRAM.md)を参照してください。

### 次の一手の選択や対戦用の盤面生成に使う場合

次の一手は、開封済みマスと発見した備品から作った `PublicState` と戦略の記憶を使って求めます。新規対局は `new PublicState(preset)` と `PolicyMemory.Create(strategy)` で開始します。途中局面を `new PublicState(preset, opened, discovered)` で復元する場合、L06・L15 以外では `PolicyMemory.Create(strategy, state.Generation)` を使えます。L06・L15 ではその局面に対応する記憶も復元するか、対局の先頭から各手の提案を求め、記録した観測を順に適用します。

`PolicyEvaluator` は `new PolicyEvaluator(preset, broker)` で作り、同じ構成の評価に再利用します。`validateImportedState` は、利用者の入力などから作った未検証の局面で `true`、合法な隠し盤面の観測で対局を進めている場合は `false` にします。回収や定跡で手が決まるときは `EvaluateAsync` が計数を省くため、外部入力から作った未完了局面は先に `RequestParentAsync` で合法配置の存在を確認します。

```csharp
using System.Threading;
using System.Threading.Tasks;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

static async Task<PolicyProposal?> NextMoveAsync(
    PublicState state,
    PolicyMemory memory,
    PolicyEvaluator evaluator,
    ObservationBroker broker,
    bool validateImportedState,
    CancellationToken cancellationToken
)
{
    if (state.IsComplete)
        return null;

    if (validateImportedState)
    {
        using var lease = await broker.RequestParentAsync(state, cancellationToken);
    }

    var plan = Policy.Prepare(state, memory);
    return Policy.Finish(plan, await evaluator.EvaluateAsync(plan, cancellationToken));
}
```

検証用のリースは評価の前に解放します。観測を満たす配置がない場合、計数は `InconsistentPublicStateException` を送出します。入力を訂正したら、同じ `ObservationBroker` と `PolicyEvaluator` で評価をやり直せます。

戻り値が `null` なら全回収済みです。提案があれば `proposal.Cell` を開封し、そのセルの実際の観測結果を `Placement? observedItem` として渡します。空なら `null`、備品なら新たな発見でも既知の備品の回収でもその配置を渡します。

```csharp
var observation = new Observation(state, proposal.Cell, observedItem);
memory = Policy.Apply(memory, proposal, observation);
state = observation.After;
```

対戦の隠し盤面は、構成ごとに `CompiledSampler` を一度作り、対局ごとに `Sample()` で合法配置を一様に抽選します。人とCPUが同じ盤面を解く場合は、一度の抽選結果を双方の対局に渡します。

## 文書

目的別の読み順と実装の案内は[ドキュメント一覧](docs/README.md)を参照してください。

| 内容 | 文書 |
| --- | --- |
| 盤面、配置、観測と消費 | [ゲームモデル](docs/GAME_MODEL.md) |
| 盤面構成と出典 | [プリセット一覧](docs/PRESET_CATALOG.md) |
| 戦略の定義と共通規則 | [戦略モデル](docs/STRATEGY_MODEL.md) |
| 指標と結果の比較方法 | [評価と比較](docs/EVALUATION.md) |
| 保存ファイル、再開と再現性 | [保存形式と再現性](docs/RUN_FORMAT.md) |
| 予備検証・主検証の条件と公開データの作り方 | [検証計画](docs/VALIDATION_PLAN.md)・[結果の出力](docs/RESULT_EXPORT.md) |
| 戦略とその性質 | [戦略カタログ](docs/strategies/README.md) |
| 実装された方策と数値計算 | [ランナーの方策と数値計算](docs/RUNNER_POLICIES.md) |
| 計数に必要な整数幅 | [整数幅の根拠](docs/NUMERIC_BOUNDS.md) |

カタログは本プログラムに未実装の戦略を含んでいます。（実行可能な戦略と既定値は[ランナーと検証](docs/VALIDATION_PROGRAM.md)参照）

## 謝辞

terry-u16 様による在庫管理計算機を参考にさせていただいています。感謝申し上げます。

- [schale-inventory-management](https://github.com/terry-u16/schale-inventory-management) ([MIT License](https://github.com/terry-u16/schale-inventory-management/blob/dea3ccbabff83060e2afd5f3a9d469c3ae983d04/LICENSE))
