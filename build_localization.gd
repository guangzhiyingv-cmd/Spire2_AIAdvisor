extends SceneTree

func _initialize():
    var out = OS.get_cmdline_user_args()[0]
    var dir = get_script().resource_path.get_base_dir()
    var pack = PCKPacker.new()
    var err = pack.pck_start(out)
    for lang in ["zhs", "zht", "eng"]:
        if err == OK:
            var path = "localization/" + lang + "/settings_ui.json"
            err = pack.add_file("res://AlphaDefectAdvisor/" + path, dir.path_join(path))
    if err == OK:
        err = pack.flush()
    print("Advisor localization pack: ", error_string(err))
    quit(0 if err == OK else 1)
