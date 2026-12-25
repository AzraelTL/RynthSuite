// Expose shared SDK types project-wide so files that reference AcObjectClass,
// AcSkillType, LootAction etc. don't each need their own using directive.
global using RynthCore.Loot;
// Which Monsters rule covers a monster (Plugins\Shared\MonsterRuleMatch.cs): combat, pets, /ra equipfor.
global using RynthCore.MonsterRules;
