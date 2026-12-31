using System.Text;
using System.Text.Json;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Persistence;

/// <summary>Persistência da biblioteca global de terrenos reutilizáveis entre projetos.</summary>
public interface ITerrainLibraryRepository
{
    string Serialize(IReadOnlyList<SavedTerrain> terrains);
    IReadOnlyList<SavedTerrain> Deserialize(string rawData);
    void SaveToFile(string filePath, IReadOnlyList<SavedTerrain> terrains);
    IReadOnlyList<SavedTerrain> LoadFromFile(string filePath);
}

/// <summary>Implementação JSON atômica que reaproveita os DTOs de BuildSpace do repositório de projetos.</summary>
public sealed class JsonTerrainLibraryRepository : ITerrainLibraryRepository
{
    private const int CurrentSchemaVersion = 1;

    public string Serialize(IReadOnlyList<SavedTerrain> terrains)
    {
        ArgumentNullException.ThrowIfNull(terrains);
        var dto = new TerrainLibraryDto
        {
            SchemaVersion = CurrentSchemaVersion,
            Terrains = terrains
                .Select(JsonProjectRepository.MapSavedTerrainToDto)
                .ToList()
        };
        return JsonSerializer.Serialize(dto, JsonProjectRepository.SharedJsonOptions);
    }

    public IReadOnlyList<SavedTerrain> Deserialize(string rawData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawData);
        var dto = JsonSerializer.Deserialize<TerrainLibraryDto>(rawData, JsonProjectRepository.SharedJsonOptions)
            ?? throw new InvalidDataException("Biblioteca de terrenos vazia ou inválida.");
        if (dto.SchemaVersion < 0 || dto.SchemaVersion > CurrentSchemaVersion)
            throw new InvalidDataException($"Versão da biblioteca de terrenos {dto.SchemaVersion} incompatível com esta versão do aplicativo.");

        // Remove duplicatas pelo nome (case-insensitive), preservando a última entrada válida.
        var byName = new Dictionary<string, SavedTerrain>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var entry in dto.Terrains ?? [])
        {
            var mapped = JsonProjectRepository.MapSavedTerrainFromDto(entry);
            if (mapped is null) continue;
            if (!byName.ContainsKey(mapped.Name))
                order.Add(mapped.Name);
            byName[mapped.Name] = mapped;
        }

        return order.Select(name => byName[name]).ToArray();
    }

    public void SaveToFile(string filePath, IReadOnlyList<SavedTerrain> terrains)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(terrains);

        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        // Escreve em arquivo temporário vizinho para evitar truncamento em caso de falha.
        string temporaryPath = Path.Combine(dir!, $".terrains-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, Serialize(terrains), new UTF8Encoding(false));
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public IReadOnlyList<SavedTerrain> LoadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            return [];

        return Deserialize(File.ReadAllText(filePath, Encoding.UTF8));
    }

    private sealed class TerrainLibraryDto
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public List<JsonProjectRepository.SavedTerrainDto>? Terrains { get; set; }
    }
}
