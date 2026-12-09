# 文字を画像に置換（YMM4 .NET 10 / 11）

独立したYMM4映像エフェクトプラグインです。テキストの分割をプラグイン側で有効にし、元テキストと文字入力順を使って対象文字を判定します。対象文字欄が空なら置換しません。

プラグインポータル向けの現在バージョンは `1.0.0` です。GitHub Releases の更新確認先は `HAIsanGames813/CharacterImageReplaceEffect` に設定しています。更新確認を有効にするには、この名前の公開リポジトリを用意し、`v1.0.0` 形式のリリースを公開してください。

## 使い方

1. 対象テキストに「文字ごとに分割」を有効にするか、このエフェクトを追加します（このエフェクトが分割を要求します）。
2. 「置換対象の文字」に置換したい文字または文字列を入力します。カンマ区切りで複数の文字列を指定できます。
3. 置換画像を選び、必要なら画像エフェクト欄に個別エフェクトを追加します。
4. 「画像を合成」は初期状態でONです。個別に処理した文字を1枚の画像に合成します。OFFにすると文字ごとの出力を保ちます。

一致した文字列全体を1つの置換領域として扱い、その範囲内の文字を画像1枚に置き換えます。入れ子の画像エフェクト適用後の画像寸法を使い、100%では縦横の両方が対象文字領域内に収まるよう縮小します。文字揃え点（左上、中央、右下など）を画像の基準点に合わせます。オフセットX/Yは画像だけを移動します。中心X/Yは文字揃え点からのピクセル移動で、回転中心を調整します。自動文字調整では拡大率を反映（初期ON）、回転を反映（初期OFF）を選べます。

## .NET 10 / .NET 11 ビルド

`Directory.Build.props` の `YMM4DirPath` を、ビルド対象のYMM4本体フォルダに設定します。`YukkuriMovieMaker.runtimeconfig.json` のランタイムバージョンを読み取り、net10またはnet11を自動選択します。

```powershell
dotnet build CharacterImageReplaceEffect.csproj -c Release
```

明示して選ぶ場合:

```powershell
dotnet build CharacterImageReplaceEffect.csproj -c Release -p:YMM4DotNetMajor=10
dotnet build CharacterImageReplaceEffect.csproj -c Release -p:YMM4DotNetMajor=11
```

Harmonyは.NET 10/11で動作する `Lib.Harmony 3.0.0-rc.8` を使用し、Releaseビルド時にプラグインDLLへ結合します。配布物にはプラグインDLLのみを入れ、Harmonyを別DLLとして置かないことで、別バージョンHarmonyとのロード競合を避けます。Harmonyのライセンスは `license/Harmony.txt`、合成プロセッサのライセンスは `license/CompositeImageEffect.txt` に同梱しています。

## 参照元

文字分割と元テキスト取得のHarmonyパッチ方式は [SimpleKerningEffect](https://github.com/tetra-te/SimpleKerningEffect) を参考にしています。分割要素の再合成プロセッサは [CompositeImageEffect](https://github.com/leftcontroller0518/CompositeImageEffect) のMITライセンス対象コードを改変して使用しています。ライセンスは `THIRD-PARTY-NOTICES.txt` と同梱ライセンスを参照してください。

