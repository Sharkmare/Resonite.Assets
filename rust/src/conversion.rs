use std::collections::{BTreeMap, BTreeSet};

use crate::error::{invalid_argument, invalid_operation, Error, Result};
use crate::meshes::ColorProfile;

pub(crate) fn require_stored_colour_profile(profile: ColorProfile) -> Result<()> {
    if !matches!(profile, ColorProfile::Linear | ColorProfile::SRgb) {
        return Err(invalid_argument(format!(
            "Vertex colours are stored as Linear or sRGB, not {}.",
            profile.name()
        )));
    }
    Ok(())
}

// At most so many decimals and no trailing zeros, as .NET's "0.###" formats write them.
pub(crate) fn format_trimmed(value: f64, decimals: usize) -> String {
    let text = format!("{value:.decimals$}");
    let trimmed = text.trim_end_matches('0').trim_end_matches('.');
    match trimmed {
        "" | "-0" => "0".to_owned(),
        other => other.to_owned(),
    }
}

// count is in the unit the conversion documents for that loss name (vertices, primitives, attributes).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ConversionLoss {
    pub name: String,
    pub count: usize,
}

impl ConversionLoss {
    pub fn new(name: impl Into<String>, count: usize) -> Self {
        Self {
            name: name.into(),
            count,
        }
    }
}

pub struct LossLedger {
    known: BTreeSet<String>,
    allowed: BTreeSet<String>,
    counts: BTreeMap<String, usize>,
}

impl LossLedger {
    pub fn new(known_names: &[&str], allowed_names: &[String]) -> Result<Self> {
        let known: BTreeSet<String> = known_names.iter().map(|name| (*name).to_owned()).collect();
        let unknown: BTreeSet<&str> = allowed_names
            .iter()
            .map(String::as_str)
            .filter(|name| !known.contains(*name))
            .collect();
        if !unknown.is_empty() {
            return Err(invalid_argument(format!(
                "Unknown loss name: {}. This conversion defines: {}.",
                unknown.into_iter().collect::<Vec<_>>().join(", "),
                known
                    .iter()
                    .map(String::as_str)
                    .collect::<Vec<_>>()
                    .join(", ")
            )));
        }
        Ok(Self {
            known,
            allowed: allowed_names.iter().cloned().collect(),
            counts: BTreeMap::new(),
        })
    }

    pub fn is_allowed(&self, name: &str) -> bool {
        self.allowed.contains(name)
    }

    pub fn add(&mut self, name: &str, count: usize) -> Result<()> {
        if !self.known.contains(name) {
            return Err(invalid_operation(format!(
                "Loss '{name}' is not one this conversion defines."
            )));
        }
        if count > 0 {
            *self.counts.entry(name.to_owned()).or_default() += count;
        }
        Ok(())
    }

    pub fn losses(&self) -> Vec<ConversionLoss> {
        self.counts
            .iter()
            .map(|(name, count)| ConversionLoss::new(name.clone(), *count))
            .collect()
    }

    // Returns every loss, and refuses the conversion when any of them was not allowed.
    pub fn require_allowed(&self) -> Result<Vec<ConversionLoss>> {
        let losses = self.losses();
        if losses.iter().any(|loss| !self.allowed.contains(&loss.name)) {
            return Err(Error::LossRefused(losses));
        }
        Ok(losses)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NAMES: [&str; 2] = ["b-loss", "a-loss"];

    #[test]
    fn losses_are_counted_sorted_and_refused_unless_allowed() {
        let mut ledger = LossLedger::new(&NAMES, &["a-loss".to_owned()]).unwrap();
        ledger.add("b-loss", 2).unwrap();
        ledger.add("a-loss", 1).unwrap();
        ledger.add("b-loss", 0).unwrap();

        let Err(Error::LossRefused(losses)) = ledger.require_allowed() else {
            panic!("b-loss was not allowed");
        };
        assert_eq!(
            vec![
                ConversionLoss::new("a-loss", 1),
                ConversionLoss::new("b-loss", 2)
            ],
            losses
        );
    }

    #[test]
    fn unknown_names_are_refused() {
        assert!(matches!(
            LossLedger::new(&NAMES, &["c-loss".to_owned()]),
            Err(Error::InvalidArgument(_))
        ));
        let mut ledger = LossLedger::new(&NAMES, &[]).unwrap();
        assert!(ledger.add("c-loss", 1).is_err());
    }
}
