# Asking for a registry word

The registry (`../Registry.vein`) holds the words every VeinScript bundle uses with no declaration and no `need`. A word
belongs there when two bundles, or two games, need it with one meaning.

1. **Search first:** `veinc vocab heal` lists every word you can reach, by name, meaning or field.
2. **Use your own meanwhile:** declare it in your bundle (`event @Healed { who: Entity, amount: float }`); it works today.
3. **Ask:** `veinc vocab propose '@Healed' "Someone got hit points back: who, from whom, how many." "who: Entity" "healer: Entity = 0" "amount: float"`
   writes `<Name>.md` here: the meaning, the fields, the nearest words there are, and a section for why none of them
   does — fill that in.
4. **Accepted:** the word is added to `Registry.vein` with its `shared("…")` meaning (space, units, who reads it). Your
   own copy then gets the note "remove yours, the registry has it"; delete it and your bundle speaks the registry's.

A word only grows by fields added at the end, each with a default. Its name never changes: runtime identity is the bare
name, and hosts read it by string.
