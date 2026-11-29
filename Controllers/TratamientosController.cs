// ============================================================================
// CONTROLADOR DE TRATAMIENTOS MÉDICOS (TratamientosController.cs)
// ============================================================================
// Administra el ciclo de vida de los medicamentos y recetas asignadas al paciente:
// 1. Consulta de tratamientos activos (GET /api/tratamientos?pacienteId={guid}).
// 2. Registro de tratamiento y generación automática de horarios (POST /api/tratamientos).
// 3. Modificación de un tratamiento existente (PUT /api/tratamientos/{id}).
// 4. Baja lógica / Soft Delete cambiando IdEstadoTratamiento = 2 (DELETE /api/tratamientos/{id}).
// ============================================================================

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VitalBridge_Backend.Data;
using VitalBridge_Backend.DTOs;
using VitalBridge_Backend.Extensions;
using VitalBridge_Backend.Models;
using VitalBridge_Backend.Services;

namespace VitalBridge_Backend.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")] // Ruta base: /api/tratamientos
public class TratamientosController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<TratamientosController> _logger;
    private readonly FirebaseNotificationService _firebaseService;

    public TratamientosController(
        ApplicationDbContext context,
        ILogger<TratamientosController> logger,
        FirebaseNotificationService firebaseService)
    {
        _context = context;
        _logger = logger;
        _firebaseService = firebaseService;
    }

    // ========================================================================
    // 1. OBTENER TRATAMIENTOS ACTIVOS DEL PACIENTE
    // Endpoint: GET /api/tratamientos?pacienteId={guid}
    // ========================================================================
    [HttpGet]
    public async Task<IActionResult> ObtenerTratamientos(
        [FromQuery] Guid? pacienteId,
        [FromHeader(Name = "X-User-Id")] string? userIdHeader)
    {
        var usuarioId = User.ObtenerUsuarioId(Request);
        if ((!pacienteId.HasValue || pacienteId.Value == Guid.Empty) && !usuarioId.HasValue) return Ok(new List<TratamientoRespuestaDto>());
        var query = _context.Tratamientos
            .Include(t => t.UnidadMedida)
            .Include(t => t.Horarios)
            .Where(t => t.IdEstadoTratamiento == 1); // Solo tratamientos activos

        if (pacienteId.HasValue && pacienteId.Value != Guid.Empty)
        {
            query = query.Where(t => t.IdPaciente == pacienteId.Value);
        }
        else if (usuarioId.HasValue)
        {
            // Si no se pasó pacienteId pero sí el ID del cuidador, obtener tratamientos de sus pacientes
            query = query.Where(t => t.IdUsuario == usuarioId.Value);
        }

        var tratamientos = await query
            .OrderByDescending(t => t.IdTratamiento)
            .ToListAsync();

        var resultado = tratamientos.Select(t => MapearARespuestaDto(t)).ToList();
        return Ok(resultado);
    }

    // ========================================================================
    // 2. OBTENER UN TRATAMIENTO POR ID
    // Endpoint: GET /api/tratamientos/{id}
    // ========================================================================
    [HttpGet("{id}")]
    public async Task<IActionResult> ObtenerTratamientoPorId(int id)
    {
        var tratamiento = await _context.Tratamientos
            .Include(t => t.UnidadMedida)
            .Include(t => t.Horarios)
            .FirstOrDefaultAsync(t => t.IdTratamiento == id);

        if (tratamiento == null)
            return NotFound(new { exito = false, mensaje = "Tratamiento no encontrado." });

        return Ok(MapearARespuestaDto(tratamiento));
    }

    // ========================================================================
    // 3. REGISTRAR TRATAMIENTO Y GENERAR HORARIOS AUTOMÁTICOS
    // Endpoint: POST /api/tratamientos
    // ========================================================================
    [HttpPost]
    public async Task<IActionResult> CrearTratamiento(
        [FromBody] CrearTratamientoDto dto,
        [FromHeader(Name = "X-User-Id")] string? userIdHeader)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // 1. Validar que el paciente exista
        var paciente = await _context.Pacientes.FindAsync(dto.IdPaciente);
        if (paciente == null)
        {
            return NotFound(new { exito = false, mensaje = "El paciente especificado no existe." });
        }

        // 2. Resolver el ID del cuidador responsable
        Guid cuidadorId = User.ObtenerUsuarioId(Request)
            ?? (dto.IdUsuario.HasValue && dto.IdUsuario.Value != Guid.Empty ? dto.IdUsuario.Value : paciente.IdUsuario);
        if (cuidadorId == Guid.Empty)
        {
            cuidadorId = paciente.IdUsuario;
        }

        // 3. Resolver la unidad de medida correspondiente
        var idUnidadMedida = await ResolverUnidadMedidaAsync(dto.IdUnidadMedida, dto.UnidadMedida, dto.Presentacion);

        // 4. Resolver frecuencia en TimeSpan
        var frecuencia = ParseFrecuencia(dto.Frecuencia, dto.Horarios.Count);

        // 5. Fechas de vigencia
        var fechaInicio = dto.FechaInicio ?? DateOnly.FromDateTime(DateTime.UtcNow);

        // 6. Instanciar y guardar la cabecera del tratamiento
        var tratamiento = new Tratamiento
        {
            IdPaciente = dto.IdPaciente,
            IdUsuario = cuidadorId,
            Medicamento = dto.Medicamento.Trim(),
            Cantidad = dto.Cantidad,
            IdUnidadMedida = idUnidadMedida,
            Frecuencia = frecuencia,
            FechaInicio = fechaInicio,
            FechaFinal = dto.FechaFinal,
            Indicaciones = string.IsNullOrWhiteSpace(dto.Indicaciones) ? null : dto.Indicaciones.Trim(),
            IdEstadoTratamiento = 1 // 1 = Activo
        };

        _context.Tratamientos.Add(tratamiento);
        await _context.SaveChangesAsync();

        // 7. Generar automáticamente los registros en la tabla 'horario'
        var horariosGenerados = GenerarHorarios(tratamiento, dto.Horarios);
        if (horariosGenerados.Any())
        {
            _context.Horarios.AddRange(horariosGenerados);
            await _context.SaveChangesAsync();
        }

        // 8. Cargar navegación para respuesta enriquecida
        await _context.Entry(tratamiento).Reference(t => t.UnidadMedida).LoadAsync();
        await _context.Entry(tratamiento).Collection(t => t.Horarios).LoadAsync();

        await NotificarSyncPacienteAsync(tratamiento.IdPaciente);

        return CreatedAtAction(
            nameof(ObtenerTratamientoPorId),
            new { id = tratamiento.IdTratamiento },
            MapearARespuestaDto(tratamiento, dto.Horarios, dto.Presentacion));
    }

    // ========================================================================
    // 4. ACTUALIZAR TRATAMIENTO EXISTENTE
    // Endpoint: PUT /api/tratamientos/{id}
    // ========================================================================
    [HttpPut("{id}")]
    public async Task<IActionResult> ActualizarTratamiento(int id, [FromBody] ActualizarTratamientoDto dto)
    {
        var tratamiento = await _context.Tratamientos
            .Include(t => t.UnidadMedida)
            .FirstOrDefaultAsync(t => t.IdTratamiento == id);

        if (tratamiento == null)
            return NotFound(new { exito = false, mensaje = "Tratamiento no encontrado." });

        if (!string.IsNullOrWhiteSpace(dto.Medicamento))
            tratamiento.Medicamento = dto.Medicamento.Trim();

        if (dto.Cantidad.HasValue && dto.Cantidad.Value > 0)
            tratamiento.Cantidad = dto.Cantidad.Value;

        if (dto.IdUnidadMedida.HasValue || !string.IsNullOrWhiteSpace(dto.UnidadMedida) || !string.IsNullOrWhiteSpace(dto.Presentacion))
        {
            tratamiento.IdUnidadMedida = await ResolverUnidadMedidaAsync(dto.IdUnidadMedida, dto.UnidadMedida, dto.Presentacion);
        }

        if (!string.IsNullOrWhiteSpace(dto.Frecuencia))
        {
            tratamiento.Frecuencia = ParseFrecuencia(dto.Frecuencia, dto.Horarios?.Count ?? 0);
        }

        if (dto.FechaInicio.HasValue)
            tratamiento.FechaInicio = dto.FechaInicio.Value;

        if (dto.FechaFinal.HasValue)
            tratamiento.FechaFinal = dto.FechaFinal.Value;

        if (dto.Indicaciones != null)
            tratamiento.Indicaciones = string.IsNullOrWhiteSpace(dto.Indicaciones) ? null : dto.Indicaciones.Trim();

        if (dto.IdEstadoTratamiento.HasValue && dto.IdEstadoTratamiento.Value > 0)
            tratamiento.IdEstadoTratamiento = dto.IdEstadoTratamiento.Value;

        try
        {
            // Si se enviaron horarios nuevos, regenerar los horarios futuros usando SQL directo
            if (dto.Horarios != null && dto.Horarios.Count > 0)
            {
                var ahoraUtc = DateTime.UtcNow;
                var fechaCorte = DateTime.SpecifyKind(ahoraUtc.Date.AddDays(-1), DateTimeKind.Utc);

                // 1. Asegurar REPLICA IDENTITY FULL para supabase_realtime
                try
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE toma REPLICA IDENTITY FULL; ALTER TABLE horario REPLICA IDENTITY FULL; ALTER TABLE tratamiento REPLICA IDENTITY FULL; ALTER TABLE alerta REPLICA IDENTITY FULL;");
                }
                catch { }

                // 2. Eliminar tomas y horarios futuros en la base de datos de forma limpia
                await _context.Database.ExecuteSqlRawAsync(
                    @"DELETE FROM toma WHERE id_horario IN (
                        SELECT id_horario FROM horario WHERE id_tratamiento = {0} AND dia >= {1}
                    )", id, fechaCorte);

                await _context.Database.ExecuteSqlRawAsync(
                    "DELETE FROM horario WHERE id_tratamiento = {0} AND dia >= {1}",
                    id, fechaCorte);

                // 3. Desvincular horarios anteriores del ChangeTracker para evitar DbUpdateConcurrencyException
                foreach (var entry in _context.ChangeTracker.Entries<Horario>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
                foreach (var entry in _context.ChangeTracker.Entries<Toma>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
                tratamiento.Horarios.Clear();

                // 3. Generar e insertar los nuevos horarios
                var nuevosHorarios = GenerarHorarios(tratamiento, dto.Horarios);
                if (nuevosHorarios.Any())
                {
                    _context.Horarios.AddRange(nuevosHorarios);
                }
            }

            // 4. Guardar cambios en el tratamiento
            await _context.SaveChangesAsync();

            await _context.Entry(tratamiento).Reference(t => t.UnidadMedida).LoadAsync();
            await _context.Entry(tratamiento).Collection(t => t.Horarios).LoadAsync();

            await NotificarSyncPacienteAsync(tratamiento.IdPaciente);

            return Ok(new
            {
                exito = true,
                mensaje = "Tratamiento actualizado exitosamente.",
                tratamiento = MapearARespuestaDto(tratamiento, dto.Horarios, dto.Presentacion)
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al actualizar el tratamiento {Id}", id);
            return StatusCode(500, new
            {
                exito = false,
                mensaje = $"Error al actualizar tratamiento: {ex.Message}", detalle = ex.ToString()
            });
        }
    }

    // ========================================================================
    // 5. BORRADO LÓGICO (SOFT DELETE) DE UN TRATAMIENTO
    // Endpoint: DELETE /api/tratamientos/{id}
    // ========================================================================
    [HttpDelete("{id}")]
    public async Task<IActionResult> EliminarTratamiento(int id)
    {
        var tratamiento = await _context.Tratamientos.FindAsync(id);
        if (tratamiento == null)
            return NotFound(new { exito = false, mensaje = "Tratamiento no encontrado." });

        // Borrado lógico: se cambia a Estado 2 (Finalizado)
        // preservando el histórico médico y tomas pasadas
        tratamiento.IdEstadoTratamiento = 2; // Finalizado
        await _context.SaveChangesAsync();

        // Limpiar horarios futuros/pendientes sin toma registrada para evitar residuos en dashboard o alertas
        await _context.Database.ExecuteSqlRawAsync(
            @"DELETE FROM alerta_toma_omitida WHERE id_horario IN (
                SELECT h.id_horario FROM horario h
                WHERE h.id_tratamiento = {0}
                  AND NOT EXISTS (SELECT 1 FROM toma t WHERE t.id_horario = h.id_horario)
              )",
            id);

        await _context.Database.ExecuteSqlRawAsync(
            @"DELETE FROM horario WHERE id_tratamiento = {0}
              AND NOT EXISTS (SELECT 1 FROM toma WHERE toma.id_horario = horario.id_horario)",
            id);

        await NotificarSyncPacienteAsync(tratamiento.IdPaciente);

        return Ok(new
        {
            exito = true,
            mensaje = "Tratamiento finalizado correctamente. Su historial y tomas registradas se mantienen seguros."
        });
    }

    // ========================================================================
    // MÉTODOS AUXILIARES
    // ========================================================================

    private async Task NotificarSyncPacienteAsync(Guid idPaciente)
    {
        try
        {
            var tokens = await _context.TokensFcmPaciente
                .Where(t => t.IdPaciente == idPaciente)
                .Select(t => t.Token)
                .ToListAsync();

            if (tokens.Any())
            {
                await _firebaseService.EnviarSyncTratamientosPacienteAsync(tokens, idPaciente);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo notificar sincronización silenciosa al paciente {IdPaciente}", idPaciente);
        }
    }

    private async Task<int> ResolverUnidadMedidaAsync(int? idUnidad, string? nombreUnidad, string? presentacion)
    {
        if (idUnidad.HasValue && idUnidad.Value > 0)
        {
            var existe = await _context.UnidadesMedida.AnyAsync(u => u.IdUnidadMedida == idUnidad.Value);
            if (existe) return idUnidad.Value;
        }

        var texto = $"{nombreUnidad} {presentacion}".ToLowerInvariant();
        if (texto.Contains("mg") || texto.Contains("mili")) return 2; // Miligramo
        if (texto.Contains("ml")) return 3; // Mililitro
        if (texto.Contains("cap") || texto.Contains("cápsula")) return 4; // Cápsula
        if (texto.Contains("got")) return 5; // Gota
        if (texto.Contains("tab") || texto.Contains("comp")) return 1; // Tableta

        return 1; // Default: Tableta
    }

    private static TimeSpan ParseFrecuencia(string? frecuenciaTexto, int cantidadHorarios)
    {
        if (!string.IsNullOrWhiteSpace(frecuenciaTexto))
        {
            if (TimeSpan.TryParse(frecuenciaTexto, out var ts))
                return ts;

            var match = Regex.Match(frecuenciaTexto, @"\d+");
            if (match.Success && int.TryParse(match.Value, out var horas) && horas > 0)
            {
                return TimeSpan.FromHours(horas);
            }
        }

        if (cantidadHorarios > 0)
        {
            var horasCalculadas = Math.Max(1, 24 / cantidadHorarios);
            return TimeSpan.FromHours(horasCalculadas);
        }

        return TimeSpan.FromHours(8); // Por defecto cada 8 horas
    }

    private static List<Horario> GenerarHorarios(Tratamiento tratamiento, List<string>? listaHoras)
    {
        var horasParsed = new List<TimeOnly>();

        if (listaHoras != null && listaHoras.Count > 0)
        {
            foreach (var h in listaHoras)
            {
                if (TryParseHora(h, out var time))
                {
                    horasParsed.Add(time);
                }
            }
        }

        if (!horasParsed.Any())
        {
            horasParsed.Add(new TimeOnly(8, 0)); // 08:00 AM por defecto
        }

        // Horizonte de generación de tomas
        // Si no tiene fecha final, generamos un lote inicial de 14 días
        var fechaInicio = tratamiento.FechaInicio;
        // Ajuste de 12h hacia atrás sobre UTC para que registros hechos de noche en México (UTC-8 a UTC-6)
        // no adelanten la fecha de inicio al día siguiente
        var hoy = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-12));
        var inicio = fechaInicio < hoy ? hoy : fechaInicio;

        DateOnly fechaFin;
        if (tratamiento.FechaFinal.HasValue)
        {
            // Limitar a máximo 60 días para proteger la base de datos
            var diasTotal = tratamiento.FechaFinal.Value.DayNumber - inicio.DayNumber;
            fechaFin = diasTotal > 60 ? inicio.AddDays(60) : tratamiento.FechaFinal.Value;
        }
        else
        {
            fechaFin = inicio.AddDays(14); // 14 días programados
        }

        var resultado = new List<Horario>();

        for (var diaActual = inicio; diaActual <= fechaFin; diaActual = diaActual.AddDays(1))
        {
            foreach (var hora in horasParsed)
            {
                var fechaHora = DateTime.SpecifyKind(diaActual.ToDateTime(hora), DateTimeKind.Utc);
                resultado.Add(new Horario
                {
                    IdTratamiento = tratamiento.IdTratamiento,
                    IdPaciente = tratamiento.IdPaciente,
                    IdUsuario = tratamiento.IdUsuario,
                    Dia = fechaHora
                });
            }
        }

        return resultado;
    }

    private static bool TryParseHora(string texto, out TimeOnly time)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            time = default;
            return false;
        }

        var formatos = new[]
        {
            "h:mm tt", "hh:mm tt", "H:mm", "HH:mm", "HH:mm:ss", "h:mm:ss tt"
        };

        if (TimeOnly.TryParseExact(texto.Trim(), formatos, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            return true;
        }

        return TimeOnly.TryParse(texto.Trim(), out time);
    }

    private static TratamientoRespuestaDto MapearARespuestaDto(
        Tratamiento t,
        List<string>? horasFallback = null,
        string? presentacionFallback = null)
    {
        // Extraer horas únicas del día de la colección de horarios
        var horasFormateadas = t.Horarios?
            .Select(h => h.Dia.ToString("h:mm tt", CultureInfo.InvariantCulture))
            .Distinct()
            .OrderBy(h => h)
            .ToList() ?? new List<string>();

        if (!horasFormateadas.Any() && horasFallback != null && horasFallback.Any())
        {
            horasFormateadas = horasFallback;
        }

        var unidadNombre = t.UnidadMedida?.NombreUnidad ?? "Tableta";
        var unidadAbrev = t.UnidadMedida?.Abreviacion ?? unidadNombre;

        var horas = t.Frecuencia.TotalHours;
        var frecuenciaTexto = horas > 0
            ? (horas == 24 ? "Una vez al día" : $"Cada {(int)horas} horas")
            : "Cada 8 horas";

        return new TratamientoRespuestaDto
        {
            IdTratamiento = t.IdTratamiento,
            IdPaciente = t.IdPaciente,
            IdUsuario = t.IdUsuario,
            Medicamento = t.Medicamento,
            Cantidad = t.Cantidad,
            IdUnidadMedida = t.IdUnidadMedida,
            UnidadMedida = unidadAbrev,
            Frecuencia = frecuenciaTexto,
            FechaInicio = t.FechaInicio,
            FechaFinal = t.FechaFinal,
            Indicaciones = t.Indicaciones,
            IdEstadoTratamiento = t.IdEstadoTratamiento,
            Activo = t.IdEstadoTratamiento == 1,
            Horarios = horasFormateadas,
            Presentacion = presentacionFallback ?? unidadNombre
        };
    }
}

