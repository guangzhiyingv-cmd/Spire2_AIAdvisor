package main

import (
	"crypto/sha256"
	"fmt"
	"os"
	"path/filepath"
	"testing"
)

// Exercise the macOS install layout without depending on a live Steam library.
func TestMacSteamLibrary(t *testing.T) {
	dir := t.TempDir()
	root, library := join(dir, "Steam"), join(dir, "外置硬盘 Steam 库")
	game := join(library, "steamapps", "common", "游戏测试")
	app := join(game, "SlayTheSpire2.app")
	bin := join(app, "Contents", "MacOS")
	write := func(path, value string) {
		t.Helper()
		if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte(value), 0644); err != nil {
			t.Fatal(err)
		}
	}
	write(join(root, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\"\n{\n\"1\"\n{\n\"path\" \""+filepath.ToSlash(library)+"\"\n}\n}")
	write(join(library, "steamapps", "appmanifest_2868840.acf"), "\"installdir\" \"游戏测试\"\n")
	write(join(bin, "SlayTheSpire2"), "")
	libs := libraries([]string{root})
	result := games(libs, "darwin")
	if len(result) != 1 || result[0] != bin || gameBin(app, "darwin") != bin {
		t.Fatalf("macOS 游戏目录定位错误：%v", result)
	}
	b := join(library, "steamapps", "workshop", "content", "2868840", "3737335127", base)
	write(join(b, "BaseLib.json"), "\ufeff"+`{"id":"BaseLib","version":"v3.4.8","dependencies":[{"id":"BaseLibCompatibilityHelper"}]}`)
	write(join(b, "BaseLib.dll"), "")
	write(join(b, "BaseLib.pck"), "")
	check := func(want bool) {
		t.Helper()
		found, err := findBase(join(bin, "mods"), libs, "v3.4.8")
		if err != nil || len(found) != 1 || found[0].usable != want {
			t.Fatalf("依赖检测错误：%v %v", found, err)
		}
	}
	check(false)
	write(join(b, "BaseLibCompatibilityHelper.json"), `{"id":"BaseLibCompatibilityHelper","version":"v0.0.0"}`)
	write(join(b, "BaseLibCompatibilityHelper.dll"), "")
	check(true)
}

func TestRetireOnlyOfficialWeights(t *testing.T) {
	dir := t.TempDir()
	dst := join(dir, "mods", advisor)
	if err := os.MkdirAll(join(dst, "models"), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(join(dir, "resource", advisor), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(join(dir, "resource", advisor, advisor+".json"), []byte(`{"id":"AlphaDefectAdvisor"}`), 0644); err != nil {
		t.Fatal(err)
	}
	const rel = "models/test.pt"
	retiredWeights[rel] = []string{fmt.Sprintf("%x", sha256.Sum256([]byte("official")))}
	defer delete(retiredWeights, rel)
	for _, data := range []string{"official", "custom"} {
		if err := os.MkdirAll(join(dst, "models"), 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(join(dst, advisor+".json"), []byte(`{"id":"AlphaDefectAdvisor"}`), 0644); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(join(dst, rel), []byte(data), 0644); err != nil {
			t.Fatal(err)
		}
		if err := updateMod(dir, join(dir, "resource"), advisor, files{advisor + ".json": fmt.Sprintf("%x", sha256.Sum256([]byte(`{"id":"AlphaDefectAdvisor"}`)))}, true); err != nil {
			t.Fatal(err)
		}
		kept, err := os.ReadFile(join(dst, rel))
		if data == "official" && !os.IsNotExist(err) || data == "custom" && (err != nil || string(kept) != data) {
			t.Fatalf("%s: %s %v", data, kept, err)
		}
	}
}
