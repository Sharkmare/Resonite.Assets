mod common;

use resonite_assets::animations::animj;
use resonite_assets::datatrees::typed_json;
use resonite_assets::json::Json;

fn cases() -> Vec<(String, bool)> {
    let manifest = String::from_utf8(common::read_fixture("json_input/cases.json")).unwrap();
    let root = Json::parse(manifest.as_bytes()).unwrap();
    let Some(Json::Array(entries)) = root.get("cases") else {
        panic!("cases.json has no cases");
    };
    entries
        .iter()
        .map(|entry| {
            let file = entry.get("file").and_then(Json::as_str).unwrap().to_owned();
            let Some(Json::Number(exit)) = entry.get("exit") else {
                panic!("{file} has no exit code");
            };
            (file, exit == "0")
        })
        .collect()
}

fn read(name: &str, file: &[u8]) -> bool {
    if name.starts_with("datatree_") {
        typed_json::parse(file).is_ok()
    } else if name.starts_with("animj_") {
        animj::parse(file).is_ok()
    } else {
        Json::parse(file).is_ok()
    }
}

#[test]
fn every_reader_refuses_what_the_others_refuse_and_accepts_the_controls() {
    let cases = cases();
    assert_eq!(cases.len(), 33);
    for (name, accepted) in cases {
        let file = common::read_fixture(&format!("json_input/{name}"));
        assert_eq!(read(&name, &file), accepted, "{name}");
    }
}
