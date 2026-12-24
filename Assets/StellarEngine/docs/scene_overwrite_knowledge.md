# シーンが VRChat のデフォルトシーンで上書きされた事例（2026-12-24）

## 何が起きたか

- `Assets/Scenes/VRCDefaultWorldScene.unity`（約 830 KB）が、VRChat SDK のデフォルトシーン（約 26 KB）に置き換わった
- 同じフォルダの `VRCDefaultWorldScene/` のマテリアルなども、新しい GUID の複製で上書きされた（`.meta` の GUID が変わり、シーンからの参照が切れる）
- Git からシーンを戻しても、Unity を起動するたびに再び上書きされた

## 原因

VRChat SDK の `Packages/com.vrchat.worlds/Editor/VRCSDK/SDK3/VRCSceneTemplateInitializer.cs`：

- `[InitializeOnLoad]` で、エディタの起動時と**スクリプトの再読み込み（ドメインリロード）のたび**に動く
- `AssetDatabase.FindAssets("t:Scene", "Assets")` が 0 件なら、テンプレート `VRCDefaultWorldScene.scenetemplate` から `Assets/Scenes/VRCDefaultWorldScene.unity` を作る（同じパスにあれば上書きする）
- 判定はアセットデータベース（Library）に登録済みのシーンで行う。ディスク上のシーンが変わっていて、まだ取り込まれていない瞬間に判定が走ると、シーンがあっても 0 件になる

今回の流れ：

1. Unity を開いたまま `git switch` でブランチを切り替えた → シーンのファイルと `.cs` が同時に書き換わった
2. `.cs` の変更でドメインリロードが起き、シーンの取り込み前に上の判定が走って 0 件 → デフォルトシーンで上書き
3. Unity を閉じてシーンを Git から戻した → 次の起動時も、変わったシーンの取り込み前に判定が走り、また上書き（3 回繰り返した）

2026-12-25 にも、Unity を開いたまま `git merge`（シーンの競合が起きて一時的に競合マーカー入りのシーンになり、すぐ戻した。同時に `.cs` も変わった）をしたところ、同じように上書きされた。シーンが壊れている・取り込み中の間にドメインリロードが重なると起きる。これを受けて、ブランチを切る運用をやめ、master に直接コミットすることにした。

`ProjectSettings.asset` の `templatePackageId` / `templateDefaultScene`（VCC のプロジェクトテンプレートの印）は関係なかった。

## 戻し方

1. **Unity を開いた状態で**（上書きされたデフォルトシーンのままでよい。保存しない）、ロードが終わるのを待つ
2. スクリプトには触れず、シーンのフォルダだけを Git から戻す（例：`git restore --source=<コミット> --worktree -- Assets/Scenes`）
3. Unity がシーンの再読み込みを聞いてくるので Reload し、File > Save で保存する
4. Unity を再起動して、上書きされないことを確かめる

Unity が開いていればシーンはその場で取り込まれ、スクリプトを変えていないのでドメインリロードも起きない。登録された後は、起動時の判定でもシーンが見つかる。

## 防ぎ方

- **Unity を開いたまま `git switch` / `git checkout` / `git restore` / `git stash` など、作業ツリーのシーン・スクリプトを書き換える操作をしない**
- ただし Unity を閉じて切り替えても安全とは限らない：閉じている間にシーンが変わると、次の起動時に取り込みの前に判定が走り、上書きされることがある（今回、閉じて戻した 2 回とも上書きされた）
- 根本的な対策（未実施）：どのブランチでも変わらないシーンを `Assets` にもう 1 つ置いておく（例：Unity で空のシーンを作って `Assets/StellarEngine/Editor/KeepScene.unity` に保存し、コミットする）。登録済みのシーンが常に 1 つ以上あるので、判定が 0 件にならない。SDK（`Packages/`）は編集しない
- シーンを Git から戻すときは、上の「戻し方」のとおり Unity を開いた状態で行う
- 戻す前に、壊れた状態も別の場所に退避しておく
