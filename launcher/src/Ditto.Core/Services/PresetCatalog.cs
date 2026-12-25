using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class PresetCatalog
{
    public const string SeriesSId = "series_s";
    public const string SeriesXId = "series_x";
    public const string SeriesXAdvancedId = "series_x_advanced";
    public const string Ps5ProId = "ps5_pro";
    public const string CustomId = "custom";

    public static readonly IReadOnlyList<GraphicsPreset> All =
    [
        new(
            SeriesSId,
            "preset_series_s",
            "preset_series_s_desc",
            "series-s",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["texture_detail"] = "1 level down",
                ["ray_reconstruction"] = "off",
                ["raw_reflections"] = "off",
                ["full_reflections"] = "off",
                ["rt_reflections"] = "off"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["desired_fps"] = "60",
                ["graphics_quality_preset"] = "1",
                ["bvh_quality"] = "medium",
                ["global_illumination_quality"] = "medium",
                ["directional_shadow_quality"] = "low",
                ["local_shadow_quality"] = "low",
                ["rt_directional_shadows"] = "low",
                ["rt_local_shadows"] = "low",
                ["rt_lod_light_shadows"] = "off",
                ["rt_dynamic_shadows"] = "off",
                ["shadow_alpha_shadow_quality"] = "medium",
                ["shadow_alpha_tinted_shadows"] = "off",
                ["shadow_long_shadows"] = "off",
                ["shadow_soft_shadows"] = "low",
                ["shadow_grass_shadows"] = "low",
                ["shadow_particle_shadows"] = "off",
                ["directional_screen_space_shadow_quality"] = "1",
                ["lighting_quality"] = "medium",
                ["reflection_quality"] = "medium",
                ["mirror_quality"] = "medium",
                ["particle_quality"] = "medium",
                ["subsurface_scatter_quality"] = "medium",
                ["tessellation"] = "medium",
                ["texture_quality"] = "medium",
                ["texture_streaming_quality"] = "medium",
                ["decal_quality"] = "default",
                ["decoration_resolution_shift"] = "default",
                ["deepsurface_quality"] = "default",
                ["fur_display_quality"] = "default",
                ["hair_gpu_memory_budget"] = "default",
                ["hair_simulation_quality"] = "default",
                ["pom_quality"] = "medium",
                ["ped_max_texture_quality"] = "default",
                ["ped_prop_max_texture_quality"] = "default",
                ["vehicle_max_texture_quality"] = "default",
                ["weapon_max_texture_quality"] = "default",
                ["vehicle_hd_count"] = "default",
                ["volumetrics_quality"] = "low",
                ["volumetrics_lighting_quality"] = "low",
                ["volumetrics_raymarch_resolution_unclamped"] = "off",
                ["water_quality"] = "medium",
                ["water_lighting_quality"] = "medium",
                ["water_simulation_quality"] = "medium",
                ["water_surface_wave_sim_quality"] = "medium",
                ["tree_tessellation_enabled"] = "off",
                ["async_compute_enabled"] = "default",
                ["damage_models_enabled"] = "on",
                ["map_msaa"] = "default",
                ["vrs_enabled"] = "on",
                ["timecycle_quality"] = "medium"
            }),

        new(
            SeriesXId,
            "preset_series_x",
            "preset_series_x_desc",
            "series-x",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["texture_detail"] = "full",
                ["ray_reconstruction"] = "on",
                ["rr_preset"] = "default",
                ["raw_reflections"] = "off",
                ["full_reflections"] = "off",
                ["rt_reflections"] = "off"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["desired_fps"] = "60",
                ["graphics_quality_preset"] = "2",
                ["bvh_quality"] = "high",
                ["global_illumination_quality"] = "high",
                ["directional_shadow_quality"] = "medium",
                ["local_shadow_quality"] = "medium",
                ["rt_directional_shadows"] = "medium",
                ["rt_local_shadows"] = "medium",
                ["rt_lod_light_shadows"] = "off",
                ["rt_dynamic_shadows"] = "off",
                ["shadow_alpha_shadow_quality"] = "high",
                ["shadow_alpha_tinted_shadows"] = "on",
                ["shadow_long_shadows"] = "on",
                ["shadow_soft_shadows"] = "medium",
                ["shadow_grass_shadows"] = "default",
                ["shadow_particle_shadows"] = "default",
                ["directional_screen_space_shadow_quality"] = "2",
                ["lighting_quality"] = "high",
                ["reflection_quality"] = "high",
                ["mirror_quality"] = "high",
                ["particle_quality"] = "high",
                ["subsurface_scatter_quality"] = "high",
                ["tessellation"] = "high",
                ["texture_quality"] = "high",
                ["texture_streaming_quality"] = "high",
                ["decal_quality"] = "default",
                ["decoration_resolution_shift"] = "default",
                ["deepsurface_quality"] = "default",
                ["fur_display_quality"] = "default",
                ["hair_gpu_memory_budget"] = "default",
                ["hair_simulation_quality"] = "default",
                ["pom_quality"] = "high",
                ["ped_max_texture_quality"] = "default",
                ["ped_prop_max_texture_quality"] = "default",
                ["vehicle_max_texture_quality"] = "default",
                ["weapon_max_texture_quality"] = "default",
                ["vehicle_hd_count"] = "default",
                ["volumetrics_quality"] = "medium",
                ["volumetrics_lighting_quality"] = "medium",
                ["volumetrics_raymarch_resolution_unclamped"] = "off",
                ["water_quality"] = "high",
                ["water_lighting_quality"] = "high",
                ["water_simulation_quality"] = "high",
                ["water_surface_wave_sim_quality"] = "high",
                ["tree_tessellation_enabled"] = "off",
                ["async_compute_enabled"] = "default",
                ["damage_models_enabled"] = "on",
                ["map_msaa"] = "default",
                ["vrs_enabled"] = "on",
                ["timecycle_quality"] = "high"
            }),

        // Balanced high-detail preset: full textures, ultra raw reflections, lighter shadow cost.
        // Never overrides player display, resolution, upscaler, or frame-generation preferences.
        new(
            SeriesXAdvancedId,
            "preset_series_x_adv",
            "preset_series_x_adv_desc",
            "series-x",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["texture_detail"] = "full",
                ["ray_reconstruction"] = "on",
                ["rr_preset"] = "default",
                ["rr_hit_filter"] = "bilateral3",
                ["raw_reflections"] = "on",
                ["full_reflections"] = "on",
                ["rt_reflections"] = "off"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["desired_fps"] = "60",
                ["graphics_quality_preset"] = "3",
                ["bvh_quality"] = "high",
                ["global_illumination_quality"] = "high",
                ["directional_shadow_quality"] = "low",
                ["local_shadow_quality"] = "low",
                ["rt_directional_shadows"] = "low",
                ["rt_local_shadows"] = "low",
                ["rt_lod_light_shadows"] = "off",
                ["rt_dynamic_shadows"] = "default",
                ["shadow_alpha_shadow_quality"] = "high",
                ["shadow_alpha_tinted_shadows"] = "on",
                ["shadow_long_shadows"] = "on",
                ["shadow_soft_shadows"] = "medium",
                ["shadow_grass_shadows"] = "default",
                ["shadow_particle_shadows"] = "default",
                ["directional_screen_space_shadow_quality"] = "2",
                ["lighting_quality"] = "high",
                ["reflection_quality"] = "ultra",
                ["mirror_quality"] = "default",
                ["particle_quality"] = "default",
                ["subsurface_scatter_quality"] = "high",
                ["tessellation"] = "default",
                ["texture_quality"] = "default",
                ["texture_streaming_quality"] = "default",
                ["decal_quality"] = "default",
                ["decoration_resolution_shift"] = "default",
                ["deepsurface_quality"] = "default",
                ["fur_display_quality"] = "default",
                ["hair_gpu_memory_budget"] = "default",
                ["hair_simulation_quality"] = "default",
                ["pom_quality"] = "high",
                ["ped_max_texture_quality"] = "default",
                ["ped_prop_max_texture_quality"] = "default",
                ["vehicle_max_texture_quality"] = "default",
                ["weapon_max_texture_quality"] = "default",
                ["vehicle_hd_count"] = "default",
                ["volumetrics_quality"] = "default",
                ["volumetrics_lighting_quality"] = "default",
                ["volumetrics_raymarch_resolution_unclamped"] = "default",
                ["water_quality"] = "default",
                ["water_lighting_quality"] = "high",
                ["water_simulation_quality"] = "default",
                ["water_surface_wave_sim_quality"] = "high",
                ["tree_tessellation_enabled"] = "default",
                ["async_compute_enabled"] = "default",
                ["damage_models_enabled"] = "on",
                ["map_msaa"] = "default",
                ["vrs_enabled"] = "default",
                ["timecycle_quality"] = "high"
            }),

        // Matches VODKA 0.9.1/0.9.2 PS5 Pro preset upgrade values.
        new(
            Ps5ProId,
            "preset_ps5_pro",
            "preset_ps5_pro_desc",
            "series-x",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["texture_detail"] = "full",
                ["ray_reconstruction"] = "on",
                ["rr_preset"] = "default",
                ["raw_reflections"] = "on",
                ["full_reflections"] = "on",
                ["rt_reflections"] = "off"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["desired_fps"] = "60",
                ["graphics_quality_preset"] = "3",
                ["bvh_quality"] = "high",
                ["global_illumination_quality"] = "high",
                ["directional_shadow_quality"] = "high",
                ["local_shadow_quality"] = "high",
                ["rt_directional_shadows"] = "low",
                ["rt_local_shadows"] = "ultra",
                ["rt_lod_light_shadows"] = "on",
                ["rt_dynamic_shadows"] = "on",
                ["shadow_alpha_shadow_quality"] = "high",
                ["shadow_alpha_tinted_shadows"] = "on",
                ["shadow_long_shadows"] = "on",
                ["shadow_soft_shadows"] = "high",
                ["shadow_grass_shadows"] = "high",
                ["shadow_particle_shadows"] = "on",
                ["directional_screen_space_shadow_quality"] = "2",
                ["lighting_quality"] = "high",
                ["reflection_quality"] = "ultra",
                ["mirror_quality"] = "high",
                ["particle_quality"] = "high",
                ["subsurface_scatter_quality"] = "high",
                ["tessellation"] = "high",
                ["texture_quality"] = "high",
                ["texture_streaming_quality"] = "high",
                ["decal_quality"] = "high",
                ["decoration_resolution_shift"] = "0",
                ["deepsurface_quality"] = "high",
                ["fur_display_quality"] = "high",
                ["hair_gpu_memory_budget"] = "high",
                ["hair_simulation_quality"] = "high",
                ["pom_quality"] = "high",
                ["ped_max_texture_quality"] = "ultra",
                ["ped_prop_max_texture_quality"] = "ultra",
                ["vehicle_max_texture_quality"] = "ultra",
                ["weapon_max_texture_quality"] = "high",
                ["vehicle_hd_count"] = "2",
                ["volumetrics_quality"] = "high",
                ["volumetrics_lighting_quality"] = "medium",
                ["volumetrics_raymarch_resolution_unclamped"] = "on",
                ["water_quality"] = "high",
                ["water_lighting_quality"] = "high",
                ["water_simulation_quality"] = "high",
                ["water_surface_wave_sim_quality"] = "high",
                ["tree_tessellation_enabled"] = "off",
                ["async_compute_enabled"] = "on",
                ["damage_models_enabled"] = "on",
                ["map_msaa"] = "on",
                ["vrs_enabled"] = "off",
                ["timecycle_quality"] = "medium"
            })
    ];

    public static GraphicsPreset? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static PresetSnapshot CaptureSnapshot(SettingsIniDocument doc, string consoleProfile, GraphicsPreset preset)
    {
        var snap = new PresetSnapshot { ConsoleProfile = consoleProfile };
        foreach (var key in preset.PictureValues.Keys)
        {
            snap.PictureValues[key] = doc.Get(key);
        }
        foreach (var key in preset.UntestedValues.Keys)
        {
            snap.UntestedValues[key] = doc.Get(key);
        }
        return snap;
    }

    public static void ApplyPreset(SettingsIniDocument doc, GraphicsPreset preset)
    {
        foreach (var (key, value) in preset.PictureValues)
        {
            doc.Set(key, value, SettingSection.Picture);
        }
        foreach (var (key, value) in preset.UntestedValues)
        {
            doc.Set(key, value, SettingSection.Untested);
        }
    }

    public static void RestoreSnapshot(SettingsIniDocument doc, PresetSnapshot snapshot)
    {
        foreach (var (key, value) in snapshot.PictureValues)
        {
            doc.Set(key, string.IsNullOrEmpty(value) ? "default" : value, SettingSection.Picture);
        }
        foreach (var (key, value) in snapshot.UntestedValues)
        {
            doc.Set(key, string.IsNullOrEmpty(value) ? "default" : value, SettingSection.Untested);
        }
    }

    public static string DetectMatchingPreset(SettingsIniDocument doc, string consoleProfile)
    {
        foreach (var preset in All)
        {
            if (!string.Equals(preset.ConsoleProfile, consoleProfile, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Matches(doc, preset))
            {
                return preset.Id;
            }
        }
        return CustomId;
    }

    private static bool Matches(SettingsIniDocument doc, GraphicsPreset preset)
    {
        foreach (var (key, expected) in preset.PictureValues)
        {
            var actual = doc.Get(key) ?? "default";
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        foreach (var (key, expected) in preset.UntestedValues)
        {
            var actual = doc.Get(key) ?? "default";
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }
}
