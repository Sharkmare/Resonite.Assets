//! Insertion-ordered map without removal whose equality ignores order, as indexmap's did.
use std::borrow::Borrow;
use std::collections::HashMap;
use std::fmt;
use std::hash::Hash;

// Most data tree dictionaries hold a few fields, where scanning beats keeping a hash table.
const SCAN_LIMIT: usize = 8;

#[derive(Clone)]
pub struct OrderedMap<K, V> {
    entries: Vec<(K, V)>,
    // None while the map is small enough to scan, boxed so a DataTreeNode stays at 32 bytes.
    #[allow(clippy::box_collection)]
    positions: Option<Box<HashMap<K, usize>>>,
}

impl<K, V> Default for OrderedMap<K, V> {
    fn default() -> Self {
        Self {
            entries: Vec::new(),
            positions: None,
        }
    }
}

impl<K: Hash + Eq + Clone, V> OrderedMap<K, V> {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    fn position<Q>(&self, key: &Q) -> Option<usize>
    where
        K: Borrow<Q>,
        Q: Hash + Eq + ?Sized,
    {
        match &self.positions {
            Some(positions) => positions.get(key).copied(),
            None => self
                .entries
                .iter()
                .position(|(existing, _)| existing.borrow() == key),
        }
    }

    pub fn contains_key<Q>(&self, key: &Q) -> bool
    where
        K: Borrow<Q>,
        Q: Hash + Eq + ?Sized,
    {
        self.position(key).is_some()
    }

    pub fn get<Q>(&self, key: &Q) -> Option<&V>
    where
        K: Borrow<Q>,
        Q: Hash + Eq + ?Sized,
    {
        self.position(key).map(|position| &self.entries[position].1)
    }

    pub fn get_mut<Q>(&mut self, key: &Q) -> Option<&mut V>
    where
        K: Borrow<Q>,
        Q: Hash + Eq + ?Sized,
    {
        self.position(key)
            .map(move |position| &mut self.entries[position].1)
    }

    /// A key already present keeps its place and takes the new value.
    pub fn insert(&mut self, key: K, value: V) -> Option<V> {
        if let Some(position) = self.position(&key) {
            return Some(std::mem::replace(&mut self.entries[position].1, value));
        }
        self.push(key, value);
        None
    }

    pub fn get_or_insert_with(&mut self, key: K, make: impl FnOnce() -> V) -> &mut V {
        let position = match self.position(&key) {
            Some(position) => position,
            None => {
                self.push(key, make());
                self.entries.len() - 1
            }
        };
        &mut self.entries[position].1
    }

    fn push(&mut self, key: K, value: V) {
        if let Some(positions) = &mut self.positions {
            positions.insert(key.clone(), self.entries.len());
        }
        self.entries.push((key, value));
        if self.positions.is_none() && self.entries.len() > SCAN_LIMIT {
            let positions = self
                .entries
                .iter()
                .enumerate()
                .map(|(position, (key, _))| (key.clone(), position));
            self.positions = Some(Box::new(positions.collect()));
        }
    }
}

impl<K, V> OrderedMap<K, V> {
    pub fn iter(&self) -> impl DoubleEndedIterator<Item = (&K, &V)> + ExactSizeIterator + '_ {
        self.entries.iter().map(|(key, value)| (key, value))
    }

    pub fn keys(&self) -> impl DoubleEndedIterator<Item = &K> + ExactSizeIterator + '_ {
        self.entries.iter().map(|(key, _)| key)
    }

    pub fn values(&self) -> impl DoubleEndedIterator<Item = &V> + ExactSizeIterator + '_ {
        self.entries.iter().map(|(_, value)| value)
    }

    pub fn values_mut(
        &mut self,
    ) -> impl DoubleEndedIterator<Item = &mut V> + ExactSizeIterator + '_ {
        self.entries.iter_mut().map(|(_, value)| value)
    }

    pub fn into_values(self) -> impl DoubleEndedIterator<Item = V> + ExactSizeIterator {
        self.entries.into_iter().map(|(_, value)| value)
    }
}

impl<K: Hash + Eq + Clone, V: PartialEq> PartialEq for OrderedMap<K, V> {
    fn eq(&self, other: &Self) -> bool {
        self.len() == other.len()
            && self
                .entries
                .iter()
                .all(|(key, value)| other.get(key) == Some(value))
    }
}

impl<K: Hash + Eq + Clone, V: Eq> Eq for OrderedMap<K, V> {}

impl<K: fmt::Debug, V: fmt::Debug> fmt::Debug for OrderedMap<K, V> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.debug_map().entries(self.iter()).finish()
    }
}

impl<K: Hash + Eq + Clone, V> FromIterator<(K, V)> for OrderedMap<K, V> {
    fn from_iter<I: IntoIterator<Item = (K, V)>>(entries: I) -> Self {
        let mut map = Self::new();
        for (key, value) in entries {
            map.insert(key, value);
        }
        map
    }
}

impl<K, V> IntoIterator for OrderedMap<K, V> {
    type Item = (K, V);
    type IntoIter = std::vec::IntoIter<(K, V)>;

    fn into_iter(self) -> Self::IntoIter {
        self.entries.into_iter()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn numbered(count: usize) -> OrderedMap<String, usize> {
        (0..count)
            .map(|index| (format!("key {index}"), index))
            .collect()
    }

    #[test]
    fn keys_keep_insertion_order_on_both_sides_of_the_scan_limit() {
        for count in [0, 1, SCAN_LIMIT, SCAN_LIMIT + 1, 40] {
            let map = numbered(count);
            let expected: Vec<String> = (0..count).map(|index| format!("key {index}")).collect();
            assert_eq!(expected, map.keys().cloned().collect::<Vec<_>>());
            for index in 0..count {
                assert_eq!(Some(&index), map.get(format!("key {index}").as_str()));
            }
            assert!(!map.contains_key("missing"));
        }
    }

    #[test]
    fn values_change_in_place_and_come_out_in_order() {
        for count in [3, 20] {
            let mut map = numbered(count);
            map.values_mut().for_each(|value| *value *= 2);
            assert_eq!(Some(&4), map.get("key 2"));
            let expected: Vec<usize> = (0..count).map(|index| index * 2).collect();
            assert_eq!(expected, map.into_values().collect::<Vec<_>>());
        }
    }

    #[test]
    fn a_repeated_key_keeps_its_place_and_takes_the_new_value() {
        for count in [3, 20] {
            let mut map = numbered(count);
            assert_eq!(Some(1), map.insert("key 1".to_owned(), 100));
            assert_eq!(count, map.len());
            assert_eq!("key 1", map.keys().nth(1).unwrap());
            assert_eq!(Some(&100), map.get("key 1"));
            assert_eq!(None, map.insert("new".to_owned(), 7));
            assert_eq!(Some(&7), map.get("new"));
            assert_eq!("new", map.keys().last().unwrap());
        }
    }

    #[test]
    fn get_or_insert_with_adds_once() {
        let mut map: OrderedMap<String, Vec<u8>> = OrderedMap::new();
        for round in 0..12u8 {
            map.get_or_insert_with(format!("group {}", round % 10), Vec::new)
                .push(round);
        }
        assert_eq!(10, map.len());
        assert_eq!(Some(&vec![0, 10]), map.get("group 0"));
        *map.get_mut("group 9").unwrap() = vec![99];
        assert_eq!(Some(&vec![99]), map.get("group 9"));
    }

    #[test]
    fn equality_ignores_order() {
        let forwards = numbered(12);
        let backwards: OrderedMap<String, usize> = forwards
            .iter()
            .rev()
            .map(|(key, value)| (key.clone(), *value))
            .collect();
        assert_eq!(forwards, backwards);
        let mut changed = backwards.clone();
        changed.insert("key 3".to_owned(), 0);
        assert_ne!(forwards, changed);
        assert_ne!(numbered(3), numbered(4));
    }
}
