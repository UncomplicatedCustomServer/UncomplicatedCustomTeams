using LabApi.Features.Permissions;
using LabApi.Features.Wrappers;
using PlayerRoles;
using System.Collections.Generic;
using System.Linq;
using UncomplicatedCustomTeams.API.Enums;
using UncomplicatedCustomTeams.API.Events;
using UncomplicatedCustomTeams.API.Events.EventArgs;
using UncomplicatedCustomTeams.API.Features.Runtime;
using UncomplicatedCustomTeams.Utilities;
using Team = UncomplicatedCustomTeams.API.Features.Definitions.Team;

namespace UncomplicatedCustomTeams.API.Features.Services;

/// <summary>
/// Service responsible for handling spawn logic, RNG calculations, and creating team instances.
/// </summary>
public static class TeamSpawner
{
    private static readonly System.Random _random = new();

    /// <summary>
    /// Attempts to spawn ANY team that matches the specified <see cref="WaveType"/>.
    /// This handles the full process: Evaluation, RNG, Player Selection, and Instantiation.
    /// </summary>
    /// <param name="wave">The wave type to check.</param>
    public static void TrySpawnWave(WaveType wave)
    {
        var candidates = Team.List.Where(t => IsEligibleForWave(t, wave)).ToList();

        if (candidates.Count == 0) return;

        LogManager.Debug($"Found {candidates.Count} candidate teams for wave {wave}.");

        foreach (var team in candidates)
        {
            if (CanSpawn(team, wave))
            {
                var playerRoles = GetSpectatorsForTeam(team);
                if (playerRoles.Count == 0) continue;

                var ev = new TeamSpawningEventArgs(team, playerRoles);
                UCTEvents.InvokeTeamSpawning(ev);

                if (!ev.IsAllowed || ev.PlayersToSpawn.Count == 0) continue;

                SummonedTeam.Create(team, ev.PlayersToSpawn, wave);

                if (!team.AllowConcurrentSpawns) break;
            }
        }
    }

    /// <summary>
    /// Forces a specific <see cref="Team"/> to spawn immediately, utilizing available spectators.
    /// Can optionally enforce spawn limits and required alive role conditions.
    /// </summary>
    /// <param name="team">The team definition to spawn.</param>
    /// <param name="checkMaxSpawns">If true, aborts the spawn if the team has reached its MaxSpawns limit.</param>
    /// <param name="checkAliveRoles">If true, aborts the spawn if the required alive roles are not present on the server.</param>
    /// <returns>The created <see cref="SummonedTeam"/> instance, or null if failed.</returns>
    public static SummonedTeam SpawnSpecificTeam(Team team, bool checkMaxSpawns = false, bool checkAliveRoles = false)
    {
        if (checkMaxSpawns && team.MaxSpawns != -1 && team.CurrentSpawnCount >= team.MaxSpawns)
        {
            LogManager.Debug($"Cannot spawn team {team.Name}. Max spawns reached.");
            return null;
        }

        if (checkAliveRoles && team.SpawnConditions.GetRequiredAliveRoles().Count > 0)
        {
            bool anyAlive = Player.List.Any(p => p.IsAlive && team.SpawnConditions.GetRequiredAliveRoles().Contains(p.Role));
            if (!anyAlive)
            {
                LogManager.Debug($"Cannot spawn team {team.Name}. Required alive roles not present on the server.");
                return null;
            }
        }

        var players = GetSpectatorsForTeam(team);
        if (players.Count == 0)
        {
            LogManager.Debug($"Cannot spawn team {team.Name}. No spectators available or minimum player requirement not met.");
            return null;
        }

        var ev = new TeamSpawningEventArgs(team, players);
        UCTEvents.InvokeTeamSpawning(ev);

        if (!ev.IsAllowed || ev.PlayersToSpawn.Count == 0)
        {
            return null;
        }

        return SummonedTeam.Create(team, ev.PlayersToSpawn);
    }

    /// <summary>
    /// Evaluates spawn chances for all teams matching the <paramref name="wave"/> type.
    /// Returns a list of teams that "won" the RNG roll and are eligible to spawn.
    /// </summary>
    /// <param name="wave">The wave context.</param>
    /// <returns>A list of team definitions that should spawn.</returns>
    public static List<Team> EvaluateSpawn(WaveType wave)
    {
        List<Team> winningTeams = [];

        var eligibleTeams = Team.List.Where(t => IsEligibleForWave(t, wave)).ToList();

        if (!eligibleTeams.Any())
        {
            return winningTeams;
        }

        LogManager.Debug($"Found {eligibleTeams.Count} eligible Custom Team(s) for WaveType '{wave}'. Evaluating chances.");

        foreach (var team in eligibleTeams)
        {
            if (team.MaxSpawns != -1 && team.CurrentSpawnCount >= team.MaxSpawns)
            {
                LogManager.Debug($"Team '{team.Name}' reached max spawns ({team.CurrentSpawnCount}/{team.MaxSpawns}). Skipping.");
                continue;
            }

            int chance = GetEffectiveSpawnChance(team, wave);
            int roll = _random.Next(0, 100);
            if (roll < chance)
            {
                LogManager.Debug($"Team '{team.Name}' succeeded its spawn roll! (Rolled: {roll} < {chance}). Adding to spawn list.");
                winningTeams.Add(team);

                if (!team.AllowConcurrentSpawns)
                {
                    LogManager.Debug($"Team '{team.Name}' has AllowConcurrentSpawns set to false. Stopping further evaluations for this wave.");
                    break;
                }
            }
            else
            {
                LogManager.Debug($"Team '{team.Name}' failed its spawn roll. (Rolled: {roll} >= {chance}).");
            }
        }

        if (!winningTeams.Any())
            LogManager.Debug($"No custom team succeeded their spawn roll for wave '{wave}'.");

        return winningTeams;
    }

    public static Dictionary<Player, IUCTCustomRole> AssignRoles(Team team, List<Player> availablePlayers)
    {
        var sortedRoles = team.TeamRoles
            .Where(role => role.Priority != RolePriority.None)
            .OrderBy(role => role.Priority)
            .ToList();

        Dictionary<Player, IUCTCustomRole> selectedPlayers = [];
        List<Player> pool = [.. availablePlayers.OrderBy(x => _random.Next())];

        foreach (var teamRole in sortedRoles)
        {
            int max = teamRole.MaxPlayers;
            int assignedCount = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                if (assignedCount >= max)
                    break;

                Player potentialPlayer = pool[i];

                if (HasRequiredPermission(potentialPlayer, teamRole.PermissionsRequired))
                {
                    selectedPlayers.Add(potentialPlayer, teamRole);
                    pool.RemoveAt(i);
                    assignedCount++;

                    i--;
                }
            }
        }

        return selectedPlayers;
    }

    private static bool IsEligibleForWave(Team team, WaveType wave)
    {
        var conditions = team.SpawnConditions;

        if (conditions.SpawnWave == wave)
            return true;

        if (conditions.SpawnOnBothWaves)
        {
            if (wave is WaveType.NtfWave or WaveType.ChaosWave &&
                conditions.SpawnWave is WaveType.NtfWave or WaveType.ChaosWave)
            {
                return true;
            }

            if (wave is WaveType.NtfMiniWave or WaveType.ChaosMiniWave &&
                conditions.SpawnWave is WaveType.NtfMiniWave or WaveType.ChaosMiniWave)
            {
                return true;
            }
        }

        if (conditions.AllowMiniWaves)
        {
            if (wave == WaveType.NtfMiniWave && (conditions.SpawnWave == WaveType.NtfWave || conditions.SpawnOnBothWaves))
                return true;

            if (wave == WaveType.ChaosMiniWave && (conditions.SpawnWave == WaveType.ChaosWave || conditions.SpawnOnBothWaves))
                return true;
        }

        return false;
    }

    private static int GetEffectiveSpawnChance(Team team, WaveType wave)
    {
        if (!team.SpawnConditions.SpawnOnBothWaves)
            return (int)team.SpawnChance;

        return wave switch
        {
            WaveType.NtfWave or WaveType.NtfMiniWave when team.SpawnConditions.SpawnChanceNtf >= 0 => team.SpawnConditions.SpawnChanceNtf,
            WaveType.ChaosWave or WaveType.ChaosMiniWave when team.SpawnConditions.SpawnChanceChaos >= 0 => team.SpawnConditions.SpawnChanceChaos,
            _ => (int)team.SpawnChance
        };
    }

    private static Dictionary<Player, IUCTCustomRole> GetSpectatorsForTeam(Team team)
    {
        if (team == null)
            return [];

        List<Player> allPlayers = [.. Player.List];
        int totalPlayers = allPlayers.Count;

        LogManager.Debug($"Total players: {totalPlayers}, MinPlayers required: {team.MinPlayers}");
        if (totalPlayers < team.MinPlayers)
        {
            LogManager.Debug($"Not enough players on spectator to spawn team {team.Name}.");
            return [];
        }

        List<Player> spectators = [.. allPlayers.Where(p => !p.IsAlive && p.Role == RoleTypeId.Spectator && !p.IsOverwatchEnabled)];

        var selectedPlayers = AssignRoles(team, spectators);

        if (selectedPlayers.Count == 0)
        {
            LogManager.Debug($"No spectators available to spawn for team {team.Name}.");
        }
        else
        {
            LogManager.Info($"Team {team.Name} will spawn with {selectedPlayers.Count} players.");
        }

        return selectedPlayers;
    }

    private static bool HasRequiredPermission(Player player, List<string> requiredPermissions)
    {
        if (requiredPermissions == null || requiredPermissions.Count == 0 || requiredPermissions.All(string.IsNullOrWhiteSpace))
            return true;

        foreach (var requirement in requiredPermissions)
        {
            if (string.IsNullOrWhiteSpace(requirement))
                continue;

            if (!string.IsNullOrEmpty(player.GroupName) && player.GroupName.Equals(requirement, System.StringComparison.OrdinalIgnoreCase))
            {
                LogManager.Debug($"Player {player.Nickname} has required group '{requirement}' for team role.");
                return true;
            }

            if (player.HasPermission(requirement))
            {
                LogManager.Debug($"Player {player.Nickname} has required permission '{requirement}' for team role.");
                return true;
            }
        }

        LogManager.Debug($"Player {player.Nickname} does not meet any of the required permissions/groups for team role.");
        return false;
    }

    private static bool CanSpawn(Team team, WaveType wave)
    {
        if (team.MaxSpawns != -1 && team.CurrentSpawnCount >= team.MaxSpawns)
        {
            LogManager.Debug($"Team {team.Name} reached max spawns.");
            return false;
        }

        if (team.SpawnConditions.GetRequiredAliveRoles().Count > 0)
        {
            bool anyAlive = Player.List.Any(p => p.IsAlive && team.SpawnConditions.GetRequiredAliveRoles().Contains(p.Role));
            if (!anyAlive) return false;
        }

        int chance = GetEffectiveSpawnChance(team, wave);
        int roll = _random.Next(0, 100);
        bool success = roll < chance;
        LogManager.Debug($"Team {team.Name} spawn roll: {roll} < {chance} = {success}");
        return success;
    }
}