# プリセットと出典

プリセットは、開始時に分かっている3種類の備品の寸法と個数を定める。盤面はすべて5行×9列である。IDは構成を識別するもので、イベントや周回の番号ではない。

## CLIの対象

CLIが受け付けるのは **PS09、PS10、PS11、PS13、PS17、PS18、PS20** の7構成であり、省略時はすべてを実行する。実装の定義は [Preset.cs](../src/SchaleImRunner/Model/Preset.cs) にある。表の寸法・個数はこの順で種類を表し、種類順も実行計画に保存する。

## 参照構成一覧

2026年10月18日時点の[参照計算機](../README.md#謝辞)の掲載値から、回転を同じ形状として23構成にまとめた。「CLI」列の○は実行可能な構成を示す。空マス数は45から総面積を引いた値である。

| ID | 寸法と個数 | 総個数 | 総面積 | 空マス | 面積2 | CLI |
| --- | --- | ---: | ---: | ---: | :---: | :---: |
| PS01 | 2×3を1個、1×3を3個、1×2を5個 | 9 | 25 | 20 | ○ | — |
| PS02 | 2×4を1個、2×2を2個、1×3を3個 | 6 | 25 | 20 |  | — |
| PS03 | 3×3を1個、1×4を2個、1×2を4個 | 7 | 25 | 20 | ○ | — |
| PS04 | 2×2を2個、1×3を3個、1×2を6個 | 11 | 29 | 16 | ○ | — |
| PS05 | 2×2を2個、2×3を2個、2×4を1個 | 5 | 28 | 17 |  | — |
| PS06 | 1×3を2個、2×3を2個、3×3を1個 | 5 | 27 | 18 |  | — |
| PS07 | 1×2を5個、1×3を3個、1×4を2個 | 10 | 27 | 18 | ○ | — |
| PS08 | 2×3を2個、2×4を1個、3×3を1個 | 4 | 29 | 16 |  | — |
| PS09 | 2×3を1個、1×3を5個、1×2を2個 | 8 | 25 | 20 | ○ | ○ |
| PS10 | 3×3を1個、1×4を3個、1×2を2個 | 6 | 25 | 20 | ○ | ○ |
| PS11 | 2×3を2個、1×3を5個、1×2を2個 | 9 | 31 | 14 | ○ | ○ |
| PS12 | 2×4を1個、1×4を2個、1×3を5個 | 8 | 31 | 14 |  | — |
| PS13 | 3×3を1個、2×2を4個、1×2を3個 | 8 | 31 | 14 | ○ | ○ |
| PS14 | 2×4を2個、1×3を3個、1×2を6個 | 11 | 37 | 8 | ○ | — |
| PS15 | 2×2を3個、2×3を2個、2×4を1個 | 6 | 32 | 13 |  | — |
| PS16 | 1×3を2個、2×3を3個、3×3を1個 | 6 | 33 | 12 |  | — |
| PS17 | 1×2を6個、1×3を4個、1×4を2個 | 12 | 32 | 13 | ○ | ○ |
| PS18 | 1×2を7個、1×3を3個、1×4を2個 | 12 | 31 | 14 | ○ | ○ |
| PS19 | 1×3を4個、1×4を3個、2×3を1個 | 8 | 30 | 15 |  | — |
| PS20 | 1×2を3個、2×2を4個、2×4を1個 | 8 | 30 | 15 | ○ | ○ |
| PS21 | 1×3を3個、2×2を3個、3×3を1個 | 7 | 30 | 15 |  | — |
| PS22 | 1×3を2個、2×2を3個、2×3を2個 | 7 | 30 | 15 |  | — |
| PS23 | 1×3を2個、1×4を2個、2×4を2個 | 6 | 30 | 15 |  | — |

面積2を含む12構成はPS01、PS03、PS04、PS07、PS09、PS10、PS11、PS13、PS14、PS17、PS18、PS20である。CLIの7構成はいずれも面積2を含む。

## 出典のイベントと周回

各欄はUIの周回表示に対応する構成ID。「7+」などはその周回以降を表す。根拠リンクは、そのイベントで掲載した備品の寸法と個数を含む `src/components/MainArea.tsx` の固定コミットである。

| 掲載イベント | 周回と構成 | 根拠 |
| --- | --- | --- |
| 2024/4 シャーレの総決算with連邦生徒会 | 1・4: PS01、2・5: PS02、3・6: PS03、7+: PS04 | [`c475948`](https://github.com/terry-u16/schale-inventory-management/blob/c475948/src/components/MainArea.tsx#L31-L67) |
| 2024/6/5 シャーレの総決算with連邦生徒会 | 1・4: PS05、2・5: PS06、3・6: PS07、7+: PS08 | [`6bb8aa7`](https://github.com/terry-u16/schale-inventory-management/blob/6bb8aa7/src/components/MainArea.tsx#L31-L67) |
| 2024/9/25 山海経「五塵来降」 | 1・4: PS09、2・5: PS02、3・6: PS10、7+: PS04 | [`049663d`](https://github.com/terry-u16/schale-inventory-management/blob/049663d/src/components/MainArea.tsx#L44-L80) |
| 2024/12/24 秘密のミッドナイトパーティー | 1・4: PS11、2・5: PS12、3・6: PS13、7+: PS14 | [`e25b33d`](https://github.com/terry-u16/schale-inventory-management/blob/e25b33d/src/components/MainArea.tsx#L55-L91) |
| 2025/3/12 シャーレの総決算 | 1・4: PS15、2・5: PS16、3・6: PS17、7+: PS08 | [`907590a`](https://github.com/terry-u16/schale-inventory-management/blob/907590a/src/components/MainArea.tsx#L55-L91) |
| 2025/6/25 百花繚乱「百ヨリ出ズル一輪ノ 〜いざ尋常に、水上勝負〜」 | 1・4: PS11、2・5: PS12、3・6: PS13、7+: PS14 | [`210b1d2`](https://github.com/terry-u16/schale-inventory-management/blob/210b1d24bf161b84b5beec695ada61596f4b521e/src/components/MainArea.tsx#L58-L103) |
| 2025/10/15 シャーレの総決算 | 1・3: PS15、2・4: PS18、5+: PS08 | [`5085ee4`](https://github.com/terry-u16/schale-inventory-management/blob/5085ee4/src/components/MainArea.tsx#L67-L93) |
| 2026/1/7 山海経「五塵来降」 | 1・4: PS09、2・5: PS02、3・6: PS10、7+: PS04 | [`149310e`](https://github.com/terry-u16/schale-inventory-management/blob/149310e/src/components/MainArea.tsx#L67-L103) |
| 2026/3/4 秘密のミッドナイトパーティー | 1・4: PS11、2・5: PS12、3・6: PS13、7+: PS14 | [`78e6fcd`](https://github.com/terry-u16/schale-inventory-management/blob/78e6fcd/src/components/MainArea.tsx#L67-L103) |
| 2026/5/20 シャーレの総決算 | 1・3: PS15、2・4: PS18、5+: PS08 | [`cbea5ef`](https://github.com/terry-u16/schale-inventory-management/blob/cbea5ef/src/components/MainArea.tsx#L67-L93) |
| 2026/6/10 「百ヨリ出ズル一輪ノ 〜いざ尋常に、水上勝負〜」 | 1・4: PS11、2・5: PS12、3・6: PS13、7+: PS14 | [`13be89a`](https://github.com/terry-u16/schale-inventory-management/blob/13be89a/src/components/MainArea.tsx#L58-L103) |
| 2026/8/26 DIVE into OCEAN! | 1・5・9: PS19、2・6・10: PS20、3・7・11: PS21、4・8・12: PS22、13+: PS23 | [`dea3ccba`](https://github.com/terry-u16/schale-inventory-management/blob/dea3ccbabff83060e2afd5f3a9d469c3ae983d04/src/components/MainArea.tsx#L76-L151) |

### 出典の確認範囲

PS01・PS03は2024年4月の初期公開UIのみで確認できる。残る21構成は、別イベントでの再掲も含め、少なくとも一度は備品の種類・数量が更新済みか、イベント対応が完了したと参照計算機で案内された。PS08は2024年6月の暫定掲載後、2025年3月・10月の対応完了版にも掲載された。2025年6月の対応完了通知は、当初暫定だった7周目以降も対象に含む。 [2025年3月](https://github.com/terry-u16/schale-inventory-management/blob/3197483661b9b1462bb881c23c0f661160ff4002/src/components/NotificationPanel.tsx#L6-L11)・[2025年10月](https://github.com/terry-u16/schale-inventory-management/blob/9831edb/public/locales/ja/NotificationPanel.json#L3)・[2025年6月](https://github.com/terry-u16/schale-inventory-management/blob/210b1d24bf161b84b5beec695ada61596f4b521e/public/locales/ja/NotificationPanel.json#L3)

2026年5月と6月の復刻時の掲載値は、それぞれ2025年10月と6月の数量を仮定している。復刻時の実ゲームの数量は未確認である。 [2026年5月の案内](https://github.com/terry-u16/schale-inventory-management/blob/533d708/public/locales/ja/NotificationPanel.json#L3)・[2026年6月の案内](https://github.com/terry-u16/schale-inventory-management/blob/a67f633385118c57b6208363bd1b23b152bd2499/public/locales/ja/NotificationPanel.json#L3)

## 構成選定の根拠

CLIの7構成は、2024年10月18日から2026年10月18日までの掲載・再掲構成から、面積2の備品を含み、最終反復周回専用ではないものを選んだ固定集合である。日付に応じて自動で対象が変わるものではない。

同期間の面積2入り構成のうち、PS04・PS14は最終反復周回だけに現れるため対象に含めない。PS01・PS03・PS07は同期間に掲載・再掲されていない。この選定は比較対象の範囲を定めたものであり、報酬効率や戦略の優越性を検証した結果ではない。
