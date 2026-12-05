package main

import (
	"bufio"
	"crypto/sha256"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"os/user"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func TestCacheAccess(t *testing.T) {
	cache := join(t.TempDir(), "模型 缓存")
	for i := 0; i < 2; i++ {
		if err := prepareCache(cache); err != nil {
			t.Fatal(err)
		}
	}
	for _, folder := range []string{cache, join(cache, "models", "AlphaDefect")} {
		left, err := filepath.Glob(join(folder, ".advisor-access-*"))
		if err != nil || len(left) != 0 {
			t.Fatalf("cache probes remain: %v, %v", left, err)
		}
	}
}

func TestCachePermissionConsent(t *testing.T) {
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	cache := join(root, "SpireCoach")
	if err := os.Mkdir(cache, 0700); err != nil {
		t.Fatal(err)
	}
	if runtime.GOOS == "windows" {
		account, err := user.Current()
		if err != nil {
			t.Fatal(err)
		}
		// As the owner we can change the ACL, but cannot create files until
		// the installer's scoped grant succeeds.
		out, err := exec.Command("icacls", cache, "/inheritance:r", "/grant:r", "*"+account.Uid+":(RX)").CombinedOutput()
		if err != nil {
			t.Fatalf("configure test ACL: %v: %s", err, out)
		}
		t.Cleanup(func() { exec.Command("icacls", cache, "/reset").Run() })
	} else {
		if os.Geteuid() == 0 {
			t.Skip("root bypasses owner permissions")
		}
		if err := os.Chmod(cache, 0500); err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { os.Chmod(cache, 0700) })
	}
	previous := scanner
	t.Cleanup(func() { scanner = previous })
	scanner = bufio.NewScanner(strings.NewReader("\n"))
	if err := prepareCache(cache); !errors.Is(err, os.ErrPermission) {
		t.Fatalf("declined grant: %v", err)
	}
	if err := checkCacheAccess(cache); !errors.Is(err, os.ErrPermission) {
		t.Fatalf("permissions changed after cancellation: %v", err)
	}
	scanner = bufio.NewScanner(strings.NewReader("1\n"))
	if err := prepareCache(cache); err != nil {
		t.Fatalf("accepted grant: %v", err)
	}
}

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

func TestRetireOnlyOfficialFiles(t *testing.T) {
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
	retiredFiles[rel] = []string{fmt.Sprintf("%x", sha256.Sum256([]byte("official")))}
	defer delete(retiredFiles, rel)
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

func TestRuntimeUpgrade(t *testing.T) {
	for _, tc := range []struct {
		name, old                   string
		offline, bad, install, fail bool
		code                        int
	}{
		{"missing", "0.0.0.0", false, false, true, false, 0},
		{"old", "14.51.36247.00", false, false, true, false, 0},
		{"same", vcBaseline, false, false, false, false, 0},
		{"newer", "14.52.37029.1", false, false, false, false, 0},
		{"offline usable", vcBaseline, true, false, false, false, 0},
		{"offline missing", "0.0.0.0", true, false, false, true, 0},
		{"invalid signature", "0.0.0.0", false, true, false, true, 0},
		{"cancelled", "0.0.0.0", false, false, true, true, 1602},
		{"restart", "0.0.0.0", false, false, true, false, 3010},
	} {
		t.Run(tc.name, func(t *testing.T) {
			current, called := tc.old, false
			err := updateVC(func(path string) (string, error) {
				if path == "" {
					return current, nil
				}
				if tc.bad {
					return "", errors.New("unsigned")
				}
				return vcBaseline, nil
			}, func(path string) error {
				if tc.offline {
					return errors.New("offline")
				}
				return nil
			},
				func(path string) (int, error) {
					called = true
					if tc.code == 0 {
						current = vcBaseline
					}
					return tc.code, nil
				})
			if called != tc.install || (err != nil) != tc.fail {
				t.Fatalf("install=%v err=%v", called, err)
			}
		})
	}
}
func TestInstalledMetadata(t *testing.T) {
	path := os.Getenv("ADVISOR_TEST_SIGNED_VC")
	if path == "" {
		t.Skip("optional real Windows metadata check")
	}
	old, err := inspectVC("")
	if err != nil {
		t.Fatal(err)
	}
	latest, err := inspectVC(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Log("installed", old, "signed candidate", latest)
	if !vcAtLeast(latest, vcBaseline) {
		t.Fatal(latest)
	}
}

func TestPackagedInstall(t *testing.T) {
	dir := os.Getenv("ADVISOR_TEST_PACKAGE")
	if dir == "" {
		t.Skip("optional full package integration test")
	}
	var index bundle
	if err := readJSON(join(dir, "清单.json"), &index); err != nil {
		t.Fatal(err)
	}
	game := t.TempDir()
	// Exercise the upgrade path from the previously bundled dependency.
	oldAdvisor := join(game, "mods", "renamed-advisor")
	put(t, join(oldAdvisor, advisor+".json"), `{"id":"AlphaDefectAdvisor","version":"2.9.4"}`)
	put(t, join(oldAdvisor, advisor+".dll"), "old")
	old := join(game, "mods", base)
	if err := os.MkdirAll(old, 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(join(old, "BaseLib.json"), []byte(`{"id":"BaseLib","version":"v3.4.8"}`), 0644); err != nil {
		t.Fatal(err)
	}
	for _, id := range []string{base, advisor} {
		if err := updateMod(game, dir, id, index.Files[id], true); err != nil {
			t.Fatal(err)
		}
	}
	if regular(join(oldAdvisor, advisor+".dll")) {
		t.Fatal("duplicate install remains")
	}
	for id, files := range index.Files {
		for path, want := range files {
			if got, e := fileHash(join(game, "mods", id, path)); e != nil || got != want {
				t.Fatal(path, e)
			}
		}
	}
	if version := readManifest(old, base).Version; version != index.BaseVersion || !versionOK(version, "3.4.9") {
		t.Fatalf("installed BaseLib %q, expected %q (at least 3.4.9)", version, index.BaseVersion)
	}
	if version := readManifest(join(game, "mods", advisor), advisor).Version; version != index.Version {
		t.Fatalf("installed advisor %q, expected %q", version, index.Version)
	}
}
func TestPlaneTail(t *testing.T) {
	dir := t.TempDir()
	src := join(dir, "input.pt")
	dst := join(dir, "restored.pt")
	if err := os.WriteFile(src+".planes", []byte("aebfcgd"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, err := installFile(src, dst); err != nil {
		t.Fatal(err)
	}
	b, err := os.ReadFile(dst)
	if err != nil || string(b) != "abcdefg" {
		t.Fatal(string(b), err)
	}
}

func put(t *testing.T, path, value string) {
	t.Helper()
	if e := os.MkdirAll(filepath.Dir(path), 0755); e != nil {
		t.Fatal(e)
	}
	if e := os.WriteFile(path, []byte(value), 0644); e != nil {
		t.Fatal(e)
	}
}

func TestBranchAndDuplicateUpgrade(t *testing.T) {
	game := t.TempDir()
	mods := join(game, "mods")
	dst, old := join(mods, advisor), join(mods, "旧版")
	other := join(mods, "SpireAdvisor")
	res := join(game, "资源")
	manifest := advisor + ".json"
	const id = `{"id":"AlphaDefectAdvisor"}`
	for _, dir := range []string{dst, old} {
		put(t, join(dir, manifest), id)
		put(t, join(dir, "runtime-osx-arm64.pack"), "obsolete")
		put(t, join(dir, advisor+"-0.114.0.bin"), "obsolete")
		put(t, join(dir, "settings.json"), "mine")
	}
	put(t, join(old, "models", "mine.pt"), "custom")
	put(t, join(old, "old.py"), "extra")
	put(t, join(other, manifest), `{"id":"SpireAdvisor"}`)
	put(t, join(res, advisor, manifest), id)
	owned := files{manifest: "bad"}
	if updateMod(game, res, advisor, owned, true) == nil || !regular(join(old, manifest)) || !regular(join(dst, manifest)) {
		t.Fatal("bad payload changed existing installs")
	}
	owned[manifest] = fmt.Sprintf("%x", sha256.Sum256([]byte(id)))
	for _, install := range []bool{true, true, false} {
		if err := updateMod(game, res, advisor, owned, install); err != nil {
			t.Fatal(err)
		}
		if regular(join(dst, manifest)) != install || regular(join(old, manifest)) || regular(join(dst, "runtime-osx-arm64.pack")) || regular(join(dst, advisor+"-0.114.0.bin")) || regular(join(dst, "old.py")) {
			t.Fatal("stale install or missing manifest")
		}
		for _, path := range []string{join(other, manifest), join(dst, "settings.json"), join(dst, "models", "mine.pt")} {
			if !regular(path) {
				t.Fatal("lost", path)
			}
		}
	}
	archived, err := filepath.Glob(join(game, ".advisor-install-*-preserved", "旧版", "old.py"))
	if err != nil || len(archived) != 1 {
		t.Fatal("missing archived file")
	}
}

func TestGameBranch(t *testing.T) {
	for _, mac := range []bool{false, true} {
		bin := t.TempDir()
		info := bin
		if mac {
			info = join(bin, "Contents", "Resources")
			bin = join(bin, "Contents", "MacOS")
		}
		put(t, join(info, "release_info.json"), `{"version":"v0.111.1"}`)
		if checkGame(bin, "0.114.0") == nil || checkGame(bin, "0.111.1") != nil {
			t.Fatal("wrong branch check")
		}
	}
}
