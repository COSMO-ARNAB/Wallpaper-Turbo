use turbo_protocol::{Action, Failure, dispatch};

#[test]
fn baseline_replay() {
    // Both Phase 0 JSON captures have the same exchanges except for the harness PID.
    let raw =
        std::env::var_os("TURBO_TEST_TRANSCRIPT").map(|p| std::fs::read_to_string(p).unwrap());
    let transcript = raw.as_deref().unwrap_or(include_str!("v1.tsv"));
    let mut actions = Vec::new();
    let mut pid = 0;
    for row in transcript.lines() {
        let (line, reply) = row.split_once('\t').unwrap();
        if let Some(arg) = line.strip_prefix("ui-pid ") {
            pid = arg.parse().unwrap();
        }
        let actual = dispatch(line, Some(11), |a| {
            actions.push(a);
            Ok(())
        });
        assert_eq!(actual, Some(format!("{reply}\r\n")), "{line}");
    }
    assert_eq!(transcript.lines().count(), 13);
    assert_eq!(
        actions,
        [
            Action::Layout(0),
            Action::PauseMode(2),
            Action::Mute(true),
            Action::UiPid(pid),
            Action::Pause,
            Action::Play,
            Action::Swap(11),
            Action::Trim,
            Action::PauseMode(0)
        ]
    );
}
#[test]
fn liveness_and_swap_do_not_imply_first_frame() {
    let query = |line, ready| dispatch(line, ready, |_| panic!("unexpected mutation"));
    assert_eq!(query(" ping\n", None).unwrap(), "pong\r\n");
    assert_eq!(
        dispatch("SWAP 12", Some(11), |_| Ok(())).unwrap(),
        "success\r\n"
    );
    for ready in [None, Some(11)] {
        assert_eq!(query("is-ready 12", ready).unwrap(), "loading\r\n");
    }
    assert_eq!(query("Is-Ready +012", Some(12)).unwrap(), "ready 12\r\n");
    assert_eq!(query("is-ready abc", Some(12)).unwrap(), "loading\r\n");
    assert_eq!(query("\r\n", None), None);
}
#[test]
fn errors_never_mutate() {
    for (input, error) in [
        ("  ", "empty command"),
        ("WHAT Arg", "unknown command: what"),
        ("swap 2147483648", "invalid index format"),
        (
            "layout Cover",
            "invalid layout mode. Use: stretch, fit, or fill",
        ),
        ("pause-mode  Auto ", "invalid pause mode: Auto"),
        ("mute 1", "invalid mute argument: 1"),
        ("ui-pid -1", "invalid ui pid: -1"),
    ] {
        assert_eq!(
            dispatch(input, None, |_| panic!()),
            Some(format!("error: {error}\r\n"))
        );
    }
}
#[test]
fn preserve_enum_and_integer_syntax() {
    for (line, expected) in [
        ("layout fIt", Action::Layout(1)),
        ("layout Stretch", Action::Layout(2)),
        ("pause-mode Focused", Action::PauseMode(1)),
        ("pause-mode -1", Action::PauseMode(-1)),
        ("layout Fit, Stretch", Action::Layout(3)),
        ("mute FaLSe", Action::Mute(false)),
    ] {
        assert_eq!(
            dispatch(line, None, |a| {
                assert_eq!(a, expected);
                Ok(())
            })
            .unwrap(),
            "success\r\n"
        );
    }
}
#[test]
fn propagate_engine_failure() {
    assert_eq!(
        dispatch("swap 0", None, |a| {
            assert_eq!(a, Action::Swap(0));
            Err(Failure::IndexRange(13))
        })
        .unwrap(),
        "error: invalid wallpaper index. Must be between 1 and 13\r\n"
    );
    assert_eq!(
        dispatch("play", None, |_| Err(Failure::NoSessionManager)).unwrap(),
        "error: session manager not initialized\r\n"
    );
}
