using LabApi.Features.Wrappers;
using PlayerRoles;
using UncomplicatedCustomRoles.Extensions;
using UncomplicatedCustomTeams.API.Enums;
using UncomplicatedCustomTeams.API.Features.Definitions;
using UncomplicatedCustomTeams.API.Features.Services;
using UncomplicatedCustomTeams.Utilities;
using UnityEngine;

namespace UncomplicatedCustomTeams.API.Features.Runtime;

public class SummonedCustomRole
{
    /// <summary>
    /// The <see cref="LabApi.Features.Wrappers.Player"/> instance
    /// </summary>
    public Player Player { get; }

    /// <summary>
    /// The CustomRole instance for the given player
    /// </summary>
    public IUCTCustomRole CustomRole { get; }

    public SummonedTeam Team { get; }

    /// <summary>
    /// Indicate wether the custom role has been assigned or not
    /// </summary>
    public bool IsRoleSet { get; private set; } = false;


    public SummonedCustomRole(SummonedTeam team, Player player, IUCTCustomRole role)
    {
        Player = player;
        Team = team;

        if (role is UncomplicatedCustomRole uctRole && UncomplicatedCustomRoles.API.Features.CustomRole.TryGet(uctRole.Id, out var existingUcrRole))
        {
            if (existingUcrRole is IUCTCustomRole uctImportedRole)
            {
                CustomRole = uctImportedRole;
            }
            else
            {
                CustomRole = role;
            }
        }
        else
        {
            CustomRole = role;
        }
    }

    public void Destroy()
    {
        if (Player.IsAlive)
            Player.TryRemoveCustomRole();
    }

    private void ApplyRoleSettings()
    {
        if (CustomRole.IsGodmodeEnabled)
        {
            Player.IsGodModeEnabled = true;
            LogManager.Debug($"{CustomRole.Name} is about to receive GodMode. Enabling...");
        }

        if (CustomRole.IsBypassEnabled)
        {
            Player.IsBypassEnabled = true;
            LogManager.Debug($"{CustomRole.Name} is about to receive Bypass. Enabling...");
        }

        if (CustomRole.IsNoclipEnabled)
        {
            Player.IsNoclipEnabled = true;
            LogManager.Debug($"{CustomRole.Name} is about to receive Noclip. Enabling...");
        }
    }
    public void AddRole(RoleTypeId? proposed = null)
    {
        if (CustomRole is UncomplicatedCustomRole uctRole)
        {
            RoleManager.EnsureIsRegistered(uctRole);
        }

        RoleTypeId finalRole = proposed ?? RoleTypeId.ChaosConscript;
        WaveType effectiveWave = Team.EffectiveSpawnWave;
        bool isMiniWave = effectiveWave.IsMiniWave();

        RoleChangeReason spawnReason = isMiniWave
            ? RoleChangeReason.RespawnMiniwave
            : RoleChangeReason.Respawn;

        Player.SetRole(CustomRole.Role, spawnReason, RoleSpawnFlags.None);

        if (Player.Role != CustomRole.Role)
        {
            LogManager.Debug($"Role assignment failed! Falling back to {finalRole}.");
            Player.SetRole(finalRole, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.AssignInventory);
        }
        Vector3 spawnPos;
        float? miniWaveYaw = null;
        if (Team.Definition.SpawnConditions.GetSpawnPosition() != Vector3.zero)
        {
            spawnPos = Team.Definition.SpawnConditions.GetSpawnPosition();
            LogManager.Debug($"Using custom Vector3 spawn position: {spawnPos}");
        }
        else if (isMiniWave && MiniWaveSpawnHelper.TryGetMiniWaveSpawnpoint(effectiveWave, Player.ReferenceHub, out Vector3 miniWavePos, out float horizontalRot))
        {
            spawnPos = miniWavePos;
            miniWaveYaw = horizontalRot;
            LogManager.Debug($"Using mini-wave elevator spawn position ({effectiveWave}) for role: {CustomRole.Role}");
        }
        else
        {
            switch (effectiveWave)
            {
                case WaveType.NtfWave:
                case WaveType.NtfMiniWave:
                    spawnPos = RoleTypeId.NtfCaptain.GetRandomSpawnLocation();
                    LogManager.Debug($"Using NTF spawn position for role: {CustomRole.Role}");
                    break;

                case WaveType.ChaosWave:
                case WaveType.ChaosMiniWave:
                    spawnPos = RoleTypeId.ChaosConscript.GetRandomSpawnLocation();
                    LogManager.Debug($"Using Chaos spawn position for role: {CustomRole.Role}");
                    break;

                default:
                    spawnPos = finalRole.GetRandomSpawnLocation();
                    LogManager.Debug($"Using fallback spawn for role: {CustomRole.Role}");
                    break;
            }
        }
        CustomRole.Set(Player);

        Vector3 spawnAngle = Team.Definition.SpawnConditions.GetSpawnRotation();
        Quaternion spawnRot = spawnAngle != Vector3.zero
            ? Quaternion.Euler(spawnAngle)
            : miniWaveYaw.HasValue
                ? Quaternion.Euler(0f, miniWaveYaw.Value, 0f)
                : Quaternion.identity;
        Player.Position = spawnPos;
        Player.Rotation = spawnRot;
        ApplyRoleSettings();
        IsRoleSet = true;
    }
}