//! JSON forms of the readers, a repeated key written as `{"$entries": [[key, value], ...]}`.

use sha2::{Digest, Sha256};

use super::documents::{UnityFile, UnityReference};
use super::human_description::{UnityHumanDescription, UnityHumanFields, UnityHumanVector};
use super::material::{UnityMaterial, UnityMaterialNumber, UnityMaterialVector};
use super::package::UnityPackage;
use super::texture_importer::{UnityTextureFields, UnityTextureImporter};
use super::yaml::YamlNode;
use crate::json::Json;

pub const REPEATED_KEYS_FORM: &str = "$entries";

pub fn node(value: &YamlNode) -> Json {
    match value {
        YamlNode::Scalar(text) => Json::string(text.clone()),
        YamlNode::Sequence(items) => Json::Array(items.iter().map(node).collect()),
        YamlNode::Mapping(entries) if value.has_repeated_keys() => Json::Object(vec![(
            REPEATED_KEYS_FORM.to_owned(),
            Json::Array(
                entries
                    .iter()
                    .map(|(key, item)| Json::Array(vec![Json::string(key.clone()), node(item)]))
                    .collect(),
            ),
        )]),
        YamlNode::Mapping(entries) => Json::Object(
            entries
                .iter()
                .map(|(key, item)| (key.clone(), node(item)))
                .collect(),
        ),
    }
}

pub fn documents(file: &UnityFile) -> Json {
    Json::Array(
        file.documents
            .iter()
            .map(|document| {
                Json::Object(vec![
                    ("class_id".into(), Json::integer(document.class_id)),
                    ("file_id".into(), Json::string(document.file_id.to_string())),
                    ("stripped".into(), Json::Bool(document.stripped)),
                    ("type".into(), Json::string(document.type_name.clone())),
                    ("fields".into(), node(&document.fields)),
                ])
            })
            .collect(),
    )
}

pub fn reference(value: Option<&UnityReference>) -> Json {
    value.map_or(Json::Null, |reference| {
        Json::Object(vec![
            (
                "file_id".into(),
                Json::string(reference.file_id.to_string()),
            ),
            ("guid".into(), optional_string(reference.guid.clone())),
            (
                "type".into(),
                reference.reference_type.map_or(Json::Null, Json::integer),
            ),
        ])
    })
}

fn vector(value: &UnityMaterialVector) -> Json {
    Json::Object(vec![
        ("x".into(), Json::string(value.x.clone())),
        ("y".into(), Json::string(value.y.clone())),
    ])
}

fn strings(values: &[String]) -> Json {
    Json::Array(values.iter().cloned().map(Json::String).collect())
}

fn numbers(values: &[UnityMaterialNumber]) -> Json {
    Json::Array(
        values
            .iter()
            .map(|number| {
                Json::Object(vec![
                    ("name".into(), Json::string(number.name.clone())),
                    ("value".into(), Json::string(number.value.clone())),
                ])
            })
            .collect(),
    )
}

fn human_fields(fields: &UnityHumanFields) -> Json {
    Json::Object(
        fields
            .iter()
            .map(|(name, value)| (name.clone(), optional_string(value.clone())))
            .collect(),
    )
}

fn human_vector(vector: &UnityHumanVector) -> Json {
    let mut parts = vec![
        ("x".to_owned(), Json::string(vector.x.clone())),
        ("y".to_owned(), Json::string(vector.y.clone())),
        ("z".to_owned(), Json::string(vector.z.clone())),
    ];
    if let Some(w) = &vector.w {
        parts.push(("w".to_owned(), Json::string(w.clone())));
    }
    Json::Object(parts)
}

pub fn human_description(description: &UnityHumanDescription) -> Json {
    let human = description.human.iter().map(|bone| {
        Json::Object(vec![
            ("bone_name".into(), Json::string(bone.bone_name.clone())),
            ("human_name".into(), Json::string(bone.human_name.clone())),
            (
                "limit".into(),
                Json::Object(vec![
                    ("min".into(), human_vector(&bone.limit.min)),
                    ("max".into(), human_vector(&bone.limit.max)),
                    ("value".into(), human_vector(&bone.limit.value)),
                    ("length".into(), optional_string(bone.limit.length.clone())),
                    (
                        "modified".into(),
                        optional_string(bone.limit.modified.clone()),
                    ),
                ]),
            ),
        ])
    });
    let skeleton = description.skeleton.iter().map(|bone| {
        Json::Object(vec![
            ("name".into(), Json::string(bone.name.clone())),
            (
                "parent_name".into(),
                optional_string(bone.parent_name.clone()),
            ),
            ("position".into(), human_vector(&bone.position)),
            ("rotation".into(), human_vector(&bone.rotation)),
            ("scale".into(), human_vector(&bone.scale)),
            (
                "transform_modified".into(),
                optional_string(bone.transform_modified.clone()),
            ),
        ])
    });
    Json::Object(vec![
        ("guid".into(), Json::string(description.guid.clone())),
        (
            "serialized_version".into(),
            optional_string(description.serialized_version.clone()),
        ),
        ("importer".into(), human_fields(&description.importer)),
        ("settings".into(), human_fields(&description.settings)),
        (
            "root_motion_bone_rotation".into(),
            description
                .root_motion_bone_rotation
                .as_ref()
                .map_or(Json::Null, human_vector),
        ),
        ("human".into(), Json::Array(human.collect())),
        ("skeleton".into(), Json::Array(skeleton.collect())),
    ])
}

fn texture_fields(fields: &UnityTextureFields) -> Json {
    Json::Object(
        fields
            .iter()
            .map(|(name, value)| (name.clone(), optional_string(value.clone())))
            .collect(),
    )
}

pub fn texture_importer(importer: &UnityTextureImporter) -> Json {
    Json::Object(vec![
        ("guid".into(), Json::string(importer.guid.clone())),
        (
            "serialized_version".into(),
            optional_string(importer.serialized_version.clone()),
        ),
        ("settings".into(), texture_fields(&importer.settings)),
        ("mipmaps".into(), texture_fields(&importer.mipmaps)),
        ("sampler".into(), texture_fields(&importer.sampler)),
        ("normal_map".into(), texture_fields(&importer.normal_map)),
        ("sprite".into(), texture_fields(&importer.sprite)),
        (
            "platforms".into(),
            Json::Array(importer.platforms.iter().map(texture_fields).collect()),
        ),
    ])
}

pub fn material(unity_material: &UnityMaterial) -> Json {
    Json::Object(vec![
        ("name".into(), Json::string(unity_material.name.clone())),
        ("shader".into(), reference(unity_material.shader.as_ref())),
        ("parent".into(), reference(unity_material.parent.as_ref())),
        ("keywords".into(), strings(&unity_material.keywords)),
        (
            "invalid_keywords".into(),
            strings(&unity_material.invalid_keywords),
        ),
        (
            "custom_render_queue".into(),
            Json::integer(unity_material.custom_render_queue),
        ),
        (
            "lightmap_flags".into(),
            Json::integer(unity_material.lightmap_flags),
        ),
        (
            "double_sided_gi".into(),
            Json::Bool(unity_material.double_sided_gi),
        ),
        (
            "enable_instancing_variants".into(),
            Json::Bool(unity_material.enable_instancing_variants),
        ),
        (
            "disabled_shader_passes".into(),
            strings(&unity_material.disabled_shader_passes),
        ),
        (
            "string_tags".into(),
            Json::Array(
                unity_material
                    .string_tags
                    .iter()
                    .map(|(key, value)| {
                        Json::Array(vec![Json::string(key.clone()), Json::string(value.clone())])
                    })
                    .collect(),
            ),
        ),
        (
            "textures".into(),
            Json::Array(
                unity_material
                    .textures
                    .iter()
                    .map(|texture| {
                        Json::Object(vec![
                            ("name".into(), Json::string(texture.name.clone())),
                            ("texture".into(), reference(Some(&texture.texture))),
                            ("scale".into(), vector(&texture.scale)),
                            ("offset".into(), vector(&texture.offset)),
                        ])
                    })
                    .collect(),
            ),
        ),
        ("floats".into(), numbers(&unity_material.floats)),
        ("ints".into(), numbers(&unity_material.ints)),
        (
            "colors".into(),
            Json::Array(
                unity_material
                    .colors
                    .iter()
                    .map(|color| {
                        Json::Object(vec![
                            ("name".into(), Json::string(color.name.clone())),
                            ("r".into(), Json::string(color.r.clone())),
                            ("g".into(), Json::string(color.g.clone())),
                            ("b".into(), Json::string(color.b.clone())),
                            ("a".into(), Json::string(color.a.clone())),
                        ])
                    })
                    .collect(),
            ),
        ),
    ])
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn optional_string(value: Option<String>) -> Json {
    value.map_or(Json::Null, Json::String)
}

pub fn package(unity_package: &UnityPackage) -> Json {
    let entries = unity_package
        .entries
        .iter()
        .map(|entry| {
            Json::Object(vec![
                ("guid".into(), Json::string(entry.guid.clone())),
                ("path".into(), Json::string(entry.path.clone())),
                (
                    "pathname_extra_lines".into(),
                    Json::Array(
                        entry
                            .pathname_extra_lines
                            .iter()
                            .cloned()
                            .map(Json::String)
                            .collect(),
                    ),
                ),
                (
                    "meta_sha256".into(),
                    optional_string(entry.meta.as_deref().map(|meta| hex(&Sha256::digest(meta)))),
                ),
                (
                    "asset_length".into(),
                    if entry.has_asset {
                        Json::integer(entry.asset_length)
                    } else {
                        Json::Null
                    },
                ),
                (
                    "asset_sha256".into(),
                    optional_string(entry.asset_sha256.clone()),
                ),
                ("preview".into(), Json::Bool(entry.has_preview)),
                (
                    "apple_double".into(),
                    Json::Array(
                        entry
                            .apple_double
                            .iter()
                            .map(|item| {
                                Json::Object(vec![
                                    ("member".into(), Json::string(item.member.clone())),
                                    ("length".into(), Json::integer(item.length)),
                                    ("sha256".into(), Json::string(item.sha256.clone())),
                                ])
                            })
                            .collect(),
                    ),
                ),
            ])
        })
        .collect();
    let icon = unity_package.icon.as_ref().map_or(Json::Null, |icon| {
        Json::Object(vec![
            ("length".into(), Json::integer(icon.length)),
            ("sha256".into(), Json::string(icon.sha256.clone())),
        ])
    });
    Json::Object(vec![
        ("icon".into(), icon),
        ("entries".into(), Json::Array(entries)),
    ])
}
