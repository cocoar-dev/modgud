@AGENTS.md

SignalARRR ships its documentation as an agent skill inside the server package.
Install it once per clone (lands in the gitignored `.agents/skills/signalarrr`,
symlinked into `.claude/skills`): `dotnet tool install --global agentskills-cli`,
then `agentskills-cli add Cocoar.SignalARRR.Server` from the repository root.
