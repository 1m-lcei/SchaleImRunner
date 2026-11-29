# CUDA の実行と PTX の再生成

CUDA バックエンドの利用には Windows、Compute Capability 8.0 以上の NVIDIA GPU、PTX ISA 9.5 に対応する NVIDIA ドライバーが必要です。通常の .NET ビルドは [`exact.ptx`](../src/SchaleImRunner/Cuda/exact.ptx) を埋め込みます。CUDA Toolkit が必要なのは [`exact.cu`](../src/SchaleImRunner/Cuda/exact.cu) から PTX を生成するときです。

同梱の PTX は Windows 版 CUDA Toolkit 13.5 の `nvcc` 13.5.37（NVVM 7.0.1、ビルド CL-39125733）で、`compute_80` を指定して生成しています。検証に使用したホストコンパイラは MSVC 14.52.37025 x64 です。出力ヘッダーは `.version 9.5` と `.target sm_80` です。

x64 の Visual Studio Developer PowerShell でリポジトリのルートに移動します。`exact.cu` や CUDA ツールチェーンを変更したときは、次のコマンドで生成結果を既存の PTX とバイト単位で照合します。Toolkit のインストール先に合わせて `$nvcc` を設定してください。

```powershell
$nvcc = Join-Path $env:ProgramFiles 'NVIDIA GPU Computing Toolkit\CUDA\v13.5\bin\nvcc.exe'
& $nvcc --version
$ptx = 'src/SchaleImRunner/Cuda/exact.ptx'
$candidate = New-TemporaryFile
try {
    & $nvcc --ptx --gpu-architecture=compute_80 -Xcompiler=/utf-8 src/SchaleImRunner/Cuda/exact.cu -o $candidate.FullName
    if ($LASTEXITCODE -ne 0) { throw 'nvcc failed.' }
    if ((Get-FileHash -LiteralPath $candidate.FullName).Hash -ne (Get-FileHash -LiteralPath $ptx).Hash) {
        throw 'Rebuilt PTX differs from exact.ptx.'
    }
} finally {
    Remove-Item -LiteralPath $candidate.FullName
}
```

PTX の更新を意図した変更では `-o` の出力先を `$ptx` に設定して再生成し、照合を再実行します。ツールチェーンの変更時は、このページのバージョンと実行要件も更新します。
