use std::collections::HashMap;
use std::sync::OnceLock;

use serde::{Deserialize, Serialize};

const EMBEDDED_CATALOG_JSON: &str = include_str!("../assets/catalog.json");
const EXPECTED_CATALOG_SCHEMA_VERSION: u32 = 1;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommandPreset {
    pub label: String,
    pub arguments: String,
    pub description: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CategoryMeta {
    pub key: String,
    pub display_name: String,
    pub short_name: String,
    pub description: String,
    pub glyph: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogEntry {
    pub id: String,
    pub display_name: String,
    pub is_gui: bool,
    pub skip_eula: bool,
    pub category: String,
    pub short_description: String,
    pub long_description: String,
    pub how_to_use: String,
    pub docs_slug: String,
    pub requires_admin_recommended: bool,
    pub fallback_glyph: String,
    #[serde(default)]
    pub presets: Vec<CommandPreset>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawCatalog {
    schema_version: u32,
    categories: Vec<CategoryMeta>,
    entries: Vec<CatalogEntry>,
}

pub struct Catalog {
    pub categories: Vec<CategoryMeta>,
    pub entries: Vec<CatalogEntry>,
    by_lower_id: HashMap<String, usize>,
}

static CATALOG: OnceLock<Catalog> = OnceLock::new();

impl Catalog {
    pub fn global() -> &'static Catalog {
        CATALOG.get_or_init(|| {
            let raw: RawCatalog = serde_json::from_str(EMBEDDED_CATALOG_JSON)
                .expect("Embedded assets/catalog.json must be valid JSON");
            assert_eq!(
                raw.schema_version, EXPECTED_CATALOG_SCHEMA_VERSION,
                "Unsupported embedded assets/catalog.json schemaVersion {}",
                raw.schema_version
            );
            let mut by_lower_id = HashMap::with_capacity(raw.entries.len());
            for (idx, entry) in raw.entries.iter().enumerate() {
                by_lower_id.insert(entry.id.to_ascii_lowercase(), idx);
            }
            Catalog {
                categories: raw.categories,
                entries: raw.entries,
                by_lower_id,
            }
        })
    }

    pub fn get(&self, id: &str) -> Option<&CatalogEntry> {
        self.by_lower_id
            .get(&id.to_ascii_lowercase())
            .map(|&idx| &self.entries[idx])
    }

    pub fn get_or_fallback(&self, id: &str, display_name: &str, is_gui: bool) -> CatalogEntry {
        if let Some(found) = self.get(id) {
            return found.clone();
        }
        CatalogEntry {
            id: id.to_string(),
            display_name: display_name.to_string(),
            is_gui,
            skip_eula: id.eq_ignore_ascii_case("RDCMan"),
            category: "misc".to_string(),
            short_description: if is_gui {
                format!("{display_name} Sysinternals desktop utility.")
            } else {
                format!("{display_name} Sysinternals command-line utility.")
            },
            long_description: format!("{display_name} is part of the Microsoft Sysinternals Suite."),
            how_to_use: if is_gui {
                "Click Launch to open this utility.".to_string()
            } else {
                "Run inline or open in Windows Terminal with arguments.".to_string()
            },
            docs_slug: id.to_ascii_lowercase(),
            requires_admin_recommended: false,
            fallback_glyph: if is_gui {
                "\u{E74C}".to_string()
            } else {
                "\u{E756}".to_string()
            },
            presets: Vec::new(),
        }
    }
}
