using CheckInApp.Converters;
using CheckInApp.Models;
using ClosedXML.Excel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Media;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Input;

namespace CheckInApp.ViewModels
{
    public partial class MainViewModel : ObservableObject
    {
        // ─── Constantes de empresa ───────────────────────────────────────
        private const string NombreEmpresa = "Comercializadora GAB S.A. DE C.V.";
        private const string DepartamentoRH = "Departamento de Recursos Humanos";
        private const string SistemaVersion = "CheckInApp v2.1";

        private readonly string _dataFilePath;
        private string _asistenciaFilePath;
        private readonly string _asistenciaUtilesPath;
        private readonly string _asistenciaRifaPath;
        private readonly string _asistenciaCobijasPath;
        private readonly string _asistenciaDespensaPath;

        [ObservableProperty] private ObservableCollection<QrResult> invitados;
        [ObservableProperty] private ObservableCollection<QrResult> invitadosFiltrados;
        [ObservableProperty] private QrResult invitadoSeleccionado;
        [ObservableProperty] private bool isLoading;
        [ObservableProperty] private string statusMessage;
        [ObservableProperty] private bool isScanning;
        [ObservableProperty] private bool mostrarDetalles;
        [ObservableProperty] private int totalInvitados;
        [ObservableProperty] private int totalAsistentes;
        [ObservableProperty] private string porcentajeAsistencia;
        [ObservableProperty] private string porcentajeAsistenciaDecimal;
        [ObservableProperty] private string textoBusqueda;
        [ObservableProperty] private string filtroSeleccionado;
        [ObservableProperty] private bool esRegistroDuplicado;

        public MainViewModel()
        {
            _dataFilePath = Path.Combine(FileSystem.AppDataDirectory, "invitados.json");
            _asistenciaUtilesPath = Path.Combine(FileSystem.AppDataDirectory, "asistencia.json");
            _asistenciaRifaPath = Path.Combine(FileSystem.AppDataDirectory, "asistencia_rifa.json");
            _asistenciaCobijasPath = Path.Combine(FileSystem.AppDataDirectory, "asistencia_cobijas.json");
            _asistenciaDespensaPath = Path.Combine(FileSystem.AppDataDirectory, "asistencia_despensa.json");
            _asistenciaFilePath = _asistenciaUtilesPath;

            Invitados = new ObservableCollection<QrResult>();
            InvitadosFiltrados = new ObservableCollection<QrResult>();
            FiltroSeleccionado = "Todos";

            CargarDatos();
        }

        partial void OnInvitadoSeleccionadoChanged(QrResult value)
            => MostrarDetalles = value != null;

        partial void OnInvitadosChanged(ObservableCollection<QrResult> value)
        {
            ActualizarEstadisticas();
            ActualizarListaFiltrada();
        }

        partial void OnTextoBusquedaChanged(string value) => FiltrarInvitados();
        partial void OnFiltroSeleccionadoChanged(string value) => FiltrarInvitados();

        // ════════════════════════════════════════════════════════════════
        //  CARGA DE EXCEL
        // ════════════════════════════════════════════════════════════════
        [RelayCommand]
        private async Task CargarExcel()
        {
            try
            {
                IsLoading = true;
                StatusMessage = "Cargando archivo Excel...";

                var resultado = await FilePicker.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona el archivo Excel",
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.macOS,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.Android,  new[] { "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" } },
                { DevicePlatform.iOS,      new[] { "org.openxmlformats.spreadsheetml.sheet" } }
            })
                });

                if (resultado != null)
                {
                    using var stream = await resultado.OpenReadAsync();
                    using var workbook = new XLWorkbook(stream);

                    // Despensa: TODO EL PERSONAL + CON DERECHO A DESPENSA
                    if (Hoja(workbook, "CON DERECHO A DESPENSA") != null)
                    {
                        await CargarPadronDespensa(workbook, resultado.FileName);
                        return;
                    }

                    // Entrega de cobijas: una hoja con CLAVE / NOMBRE / PUESTO / ENTREGA
                    if (!workbook.TryGetWorksheet("PARTICIPANTES", out _) && EsPadronEntrega(workbook))
                    {
                        await CargarPadronEntrega(workbook, resultado.FileName);
                        return;
                    }

                    // Posada: TODO EL PERSONAL DE PLANTA (asistencia) + PARTICIPANTES (rifa)
                    if (workbook.TryGetWorksheet("PARTICIPANTES", out _))
                    {
                        await CargarPadronPosada(workbook, resultado.FileName);
                        return;
                    }

                    // Formato padrón simple (rifa): una hoja con CLAVE / NOMBRE COMPLETO / PUESTO / DEPARTAMENTO
                    if (!workbook.TryGetWorksheet("TODO EL PERSONAL DE PLANTA", out _))
                    {
                        await CargarPadronRifa(workbook, resultado.FileName);
                        return;
                    }

                    _asistenciaFilePath = _asistenciaUtilesPath;

                    var hojaTodoPersonal = workbook.Worksheet("TODO EL PERSONAL DE PLANTA");
                    var hojaPrimaria = workbook.Worksheet("PRIMARIA");
                    var hojaPreescolar = workbook.Worksheet("PREESCOLAR");

                    if (hojaTodoPersonal == null || hojaPrimaria == null || hojaPreescolar == null)
                    {
                        StatusMessage = "❌ Error: No se encontraron todas las hojas requeridas (TODO EL PERSONAL DE PLANTA, PRIMARIA, PREESCOLAR)";
                        return;
                    }

                    // ========== 1. CARGAR NÓMINAS DE PRIMARIA EN UN HASHSET ==========
                    var nominasPrimaria = new HashSet<int>();
                    foreach (var row in hojaPrimaria.RowsUsed().Skip(1))
                    {
                        var nomina = row.Cell(1).GetValue<int>();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(nombre) && !nombre.ToUpper().Contains("NOMBRE"))
                            nominasPrimaria.Add(nomina);
                    }

                    // ========== 2. CARGAR NÓMINAS DE PREESCOLAR EN UN HASHSET ==========
                    var nominasPreescolar = new HashSet<int>();
                    foreach (var row in hojaPreescolar.RowsUsed().Skip(1))
                    {
                        var nomina = row.Cell(1).GetValue<int>();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(nombre) && !nombre.ToUpper().Contains("NOMBRE"))
                            nominasPreescolar.Add(nomina);
                    }

                    // ========== 3. PROCESAR TODO EL PERSONAL Y CRUZAR CON LAS HOJAS ==========
                    var data = new List<QrResult>();
                    foreach (var row in hojaTodoPersonal.RowsUsed().Skip(1))
                    {
                        try
                        {
                            var nomina = row.Cell(1).GetValue<int>();
                            var codigo = row.Cell(2).GetFormattedString().Trim();
                            var codigoBarras = row.Cell(3).GetFormattedString().Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            var supervisor = row.Cell(5).GetString()?.Trim();
                            var departamento = row.Cell(6).GetString()?.Trim();
                            var departamentoCrudo = row.Cell(6).GetString()?.Trim();

                            int cantidad = 1;
                            string nivelTexto = departamentoCrudo;

                            // Intentar extraer la cantidad si el texto empieza con número (Ej: "2 PRIMARIA", "1 Primaria")
                            if (!string.IsNullOrEmpty(departamentoCrudo))
                            {
                                var partes = departamentoCrudo.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                                if (partes.Length > 0 && int.TryParse(partes[0], out int cantExtraida))
                                {
                                    cantidad = cantExtraida;
                                }
                            }

                            if (string.IsNullOrWhiteSpace(nombre) ||
                                nombre.ToUpper().Contains("NOMBRE") ||
                                codigoBarras?.ToUpper().Contains("CODIGO") == true)
                                continue;

                            // Validamos la pertenencia a las listas de las hojas de Primaria y Preescolar
                            bool aplicaPrimaria = nominasPrimaria.Contains(nomina);
                            bool aplicaPreescolar = nominasPreescolar.Contains(nomina);
                            bool tieneDerecho = aplicaPrimaria || aplicaPreescolar;

                            data.Add(new QrResult
                            {
                                Nomina = nomina,
                                Codigo = codigo,
                                CodigoBarras = codigoBarras,
                                Nombre = nombre,
                                Supervisor = supervisor,
                                Departamento = departamento,
                                AplicaPrimaria = aplicaPrimaria,       // <--- Se llena automáticamente aquí
                                AplicaPreescolar = aplicaPreescolar,   // <--- Se llena automáticamente aquí
                                TieneDerechoAUtiles = tieneDerecho,    // <--- Se llena automáticamente aquí
                                CantidadPaquetes = cantidad,
                                FileName = resultado.FileName,
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                            });
                        }
                        catch { continue; }
                    }

                    await CargarAsistencia(data);

                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Nombre))
                        Invitados.Add(item);

                    var totalPrimaria = data.Count(x => x.AplicaPrimaria);
                    var totalPreescolar = data.Count(x => x.AplicaPreescolar);
                    var sinBeneficio = data.Count(x => !x.TieneDerechoAUtiles);

                    StatusMessage = $"✅ {Invitados.Count} empleados cargados | Primaria: {totalPrimaria} | Preescolar: {totalPreescolar} | Sin beneficio: {sinBeneficio}";
                    FiltrarInvitados();
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"❌ Error: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }
        // Posada: la hoja TODO EL PERSONAL DE PLANTA es la lista de asistencia (todos);
        // la hoja PARTICIPANTES define quién recibe boleto de la rifa.
        private async Task CargarPadronPosada(XLWorkbook workbook, string fileName)
        {
            if (!workbook.TryGetWorksheet("TODO EL PERSONAL DE PLANTA", out var hojaTodo))
            {
                StatusMessage = "❌ Falta la hoja TODO EL PERSONAL DE PLANTA";
                return;
            }
            workbook.TryGetWorksheet("PARTICIPANTES", out var hojaPart);

            static int ColPor(IXLRow enc, params string[] nombres)
            {
                var c = enc.CellsUsed().FirstOrDefault(x =>
                    nombres.Any(n => x.GetString().Trim().Equals(n, StringComparison.OrdinalIgnoreCase)));
                return c?.Address.ColumnNumber ?? 0;
            }
            static IXLRow Encabezado(IXLWorksheet h, string clave) =>
                h.RowsUsed().FirstOrDefault(r => r.CellsUsed().Any(c => c.GetString().Trim().Equals(clave, StringComparison.OrdinalIgnoreCase)));
            static string Limpia(string t) => Regex.Replace(t ?? "", @"\s+", " ").Trim();

            // ── Participantes (CLAVE → puesto / nombre)
            var encP = Encabezado(hojaPart, "CLAVE");
            if (encP == null) { StatusMessage = "❌ La hoja PARTICIPANTES no tiene columna CLAVE"; return; }
            int pClave = ColPor(encP, "CLAVE"), pNombre = ColPor(encP, "NOMBRE COMPLETO", "NOMBRE"),
                pPuesto = ColPor(encP, "PUESTO"), pDepto = ColPor(encP, "DEPARTAMENTO");
            var participantes = new Dictionary<int, (string Nombre, string Puesto, string Depto)>();
            foreach (var row in hojaPart.RowsUsed().Where(r => r.RowNumber() > encP.RowNumber()))
            {
                if (!int.TryParse(row.Cell(pClave).GetFormattedString().Trim(), out int k)) continue;
                participantes[k] = (
                    pNombre > 0 ? Limpia(row.Cell(pNombre).GetString()) : "",
                    pPuesto > 0 ? row.Cell(pPuesto).GetString().Trim() : "",
                    pDepto > 0 ? row.Cell(pDepto).GetString().Trim() : "");
            }

            // ── Todo el personal (lista de asistencia)
            var encT = Encabezado(hojaTodo, "NOMINA");
            if (encT == null) { StatusMessage = "❌ La hoja TODO EL PERSONAL DE PLANTA no tiene columna NOMINA"; return; }
            int tNomina = ColPor(encT, "NOMINA", "NÓMINA"), tCodigo = ColPor(encT, "CODIGO", "CÓDIGO"),
                tBarras = ColPor(encT, "BARRAS", "CODIGO BARRAS", "CÓDIGO DE BARRAS"),
                tNombre = ColPor(encT, "NOMBRE", "NOMBRE COMPLETO"), tDepto = ColPor(encT, "DEPARTAMENTO");
            if (tNombre == 0) { StatusMessage = "❌ Falta la columna NOMBRE en TODO EL PERSONAL DE PLANTA"; return; }

            var data = new List<QrResult>();
            var vistas = new HashSet<int>();
            int duplicadas = 0;
            foreach (var row in hojaTodo.RowsUsed().Where(r => r.RowNumber() > encT.RowNumber()))
            {
                if (!int.TryParse(row.Cell(tNomina).GetFormattedString().Trim(), out int nomina)) continue;
                var nombre = Limpia(row.Cell(tNombre).GetString());
                if (string.IsNullOrWhiteSpace(nombre)) continue;
                if (!vistas.Add(nomina)) { duplicadas++; continue; }

                bool esPart = participantes.TryGetValue(nomina, out var p);
                data.Add(new QrResult
                {
                    Nomina = nomina,
                    Codigo = tCodigo > 0 ? row.Cell(tCodigo).GetString().Trim() : nomina.ToString(),
                    CodigoBarras = tBarras > 0 ? row.Cell(tBarras).GetString().Trim() : nomina.ToString(),
                    Nombre = nombre,
                    Supervisor = esPart ? p.Puesto : "",
                    Departamento = tDepto > 0 ? row.Cell(tDepto).GetString().Trim() : "",
                    EsRifa = true,
                    EsParticipante = esPart,
                    TieneDerechoAUtiles = true,
                    ExamenMedico = true,
                    FileName = fileName,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            // Participantes que no aparecen en la lista general: se agregan para que no queden fuera
            int agregados = 0;
            foreach (var kv in participantes.Where(k => !vistas.Contains(k.Key)))
            {
                data.Add(new QrResult
                {
                    Nomina = kv.Key, Codigo = kv.Key.ToString(), CodigoBarras = kv.Key.ToString(),
                    Nombre = kv.Value.Nombre, Supervisor = kv.Value.Puesto, Departamento = kv.Value.Depto,
                    EsRifa = true, EsParticipante = true, TieneDerechoAUtiles = true, ExamenMedico = true,
                    FileName = fileName, Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
                agregados++;
            }

            if (data.Count == 0) { StatusMessage = "❌ No se encontraron empleados válidos en el archivo"; return; }

            _asistenciaFilePath = _asistenciaRifaPath;
            await CargarAsistencia(data);
            // Un boleto solo es válido para participantes
            foreach (var e in data.Where(x => !x.EsParticipante)) e.Boleto = 0;

            Invitados.Clear();
            foreach (var item in data.OrderBy(i => i.Nombre))
                Invitados.Add(item);

            StatusMessage = $"✅ {Invitados.Count} empleados cargados | {data.Count(x => x.EsParticipante)} participan en la rifa" +
                            (agregados > 0 ? $" | {agregados} participante(s) no estaban en la lista general" : "") +
                            (duplicadas > 0 ? $" | {duplicadas} duplicada(s) omitida(s)" : "");
            ActualizarEstadisticas();
            FiltrarInvitados();
            await AsegurarLectorAsync();
            if (LectorActual != "") StatusMessage += $" | {TextoLector}";
        }

        // Los archivos de RH suelen traer espacios al final del nombre de la hoja
        private static IXLWorksheet Hoja(XLWorkbook workbook, string nombre) =>
            workbook.Worksheets.FirstOrDefault(h => h.Name.Trim().Equals(nombre, StringComparison.OrdinalIgnoreCase));

        // Despensa: la lista general permite identificar a cualquiera; "CON DERECHO A DESPENSA" define a quién
        // se le entrega. "PARA RETENER DESPENSA" (opcional) marca examen médico pendiente. Sin boletos.
        private async Task CargarPadronDespensa(XLWorkbook workbook, string fileName)
        {
            var hojaTodo = workbook.Worksheets.FirstOrDefault(h =>
                h.Name.Trim().StartsWith("TODO EL PERSONAL", StringComparison.OrdinalIgnoreCase));
            if (hojaTodo == null) { StatusMessage = "❌ Falta la hoja TODO EL PERSONAL"; return; }

            // Filas de una hoja, ubicando las columnas por nombre de encabezado (null = sin encabezado NOMINA)
            static List<(int Nomina, string Codigo, string Barras, string Nombre, string Depto)> Leer(IXLWorksheet h)
            {
                var enc = h.RowsUsed().FirstOrDefault(r => r.CellsUsed().Any(c => c.GetString().Trim().Equals("NOMINA", StringComparison.OrdinalIgnoreCase)));
                if (enc == null) return null;
                int Col(string n) => enc.CellsUsed().FirstOrDefault(x => x.GetString().Trim().Equals(n, StringComparison.OrdinalIgnoreCase))?.Address.ColumnNumber ?? 0;
                int cNomina = Col("NOMINA"), cCodigo = Col("CODIGO"), cBarras = Col("BARRAS"), cNombre = Col("NOMBRE"), cDepto = Col("DEPARTAMENTO");
                var filas = new List<(int, string, string, string, string)>();
                foreach (var row in h.RowsUsed().Where(r => r.RowNumber() > enc.RowNumber()))
                {
                    if (!int.TryParse(row.Cell(cNomina).GetFormattedString().Trim(), out int nomina)) continue;
                    string Texto(int c) => c > 0 ? Regex.Replace(row.Cell(c).GetFormattedString(), @"\s+", " ").Trim() : "";
                    filas.Add((nomina, Texto(cCodigo), Texto(cBarras), Texto(cNombre), Texto(cDepto)));
                }
                return filas;
            }

            var todos = Leer(hojaTodo);
            var derecho = Leer(Hoja(workbook, "CON DERECHO A DESPENSA"));
            var hojaRet = Hoja(workbook, "PARA RETENER DESPENSA");
            var retener = hojaRet != null ? Leer(hojaRet) : new();
            if (todos == null || derecho == null || retener == null) { StatusMessage = "❌ Formato no reconocido: falta la columna NOMINA"; return; }

            var conRetencion = retener.Select(x => x.Nomina).ToHashSet();
            var conDerecho = derecho.Select(x => x.Nomina).Concat(conRetencion).ToHashSet();

            // Quien tiene derecho pero no está en la lista general también se agrega
            var data = todos.Concat(derecho).Concat(retener)
                .Where(x => !string.IsNullOrWhiteSpace(x.Nombre))
                .DistinctBy(x => x.Nomina)
                .Select(x => new QrResult
                {
                    Nomina = x.Nomina,
                    Codigo = x.Codigo,
                    CodigoBarras = x.Barras,
                    Nombre = x.Nombre,
                    Departamento = x.Depto,
                    Entrega = "DESPENSA",
                    TieneDerechoADespensa = conDerecho.Contains(x.Nomina),
                    TieneDerechoAUtiles = conDerecho.Contains(x.Nomina), // color y alerta del panel
                    ExamenMedico = !conRetencion.Contains(x.Nomina),
                    RetencionPendiente = conRetencion.Contains(x.Nomina),
                    FileName = fileName,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                }).ToList();

            if (data.Count == 0) { StatusMessage = "❌ No se encontraron empleados válidos en el archivo"; return; }

            _asistenciaFilePath = _asistenciaDespensaPath;
            await CargarAsistencia(data);

            Invitados.Clear();
            foreach (var item in data.OrderBy(i => i.Nombre))
                Invitados.Add(item);

            StatusMessage = $"✅ {data.Count} empleados cargados | {data.Count(x => x.TieneDerechoADespensa)} con despensa | {data.Count(x => x.Asistio)} ya entregadas";
            ActualizarEstadisticas();
            FiltrarInvitados();
        }

        private static bool EsPadronEntrega(XLWorkbook workbook)
        {
            var hoja = workbook.Worksheets.FirstOrDefault();
            var enc = hoja?.RowsUsed().FirstOrDefault(r =>
                r.CellsUsed().Any(c => c.GetString().Trim().Equals("CLAVE", StringComparison.OrdinalIgnoreCase)));
            return enc != null && enc.CellsUsed().Any(c => c.GetString().Trim().Equals("ENTREGA", StringComparison.OrdinalIgnoreCase));
        }

        // Entrega de artículos (cobijas): CLAVE / NOMBRE / PUESTO / ENTREGA. La credencial codifica la CLAVE.
        // Sin boletos ni lectores A/B; usa su propio archivo de asistencia para no mezclarse con útiles ni rifa.
        private async Task CargarPadronEntrega(XLWorkbook workbook, string fileName)
        {
            var hoja = workbook.Worksheets.First();
            var enc = hoja.RowsUsed().First(r =>
                r.CellsUsed().Any(c => c.GetString().Trim().Equals("CLAVE", StringComparison.OrdinalIgnoreCase)));
            int Col(params string[] nombres) =>
                enc.CellsUsed().FirstOrDefault(x => nombres.Any(n => x.GetString().Trim().Equals(n, StringComparison.OrdinalIgnoreCase)))?.Address.ColumnNumber ?? 0;

            int colClave = Col("CLAVE"), colNombre = Col("NOMBRE COMPLETO", "NOMBRE"),
                colPuesto = Col("PUESTO"), colEntrega = Col("ENTREGA");
            if (colNombre == 0) { StatusMessage = "❌ Formato no reconocido: falta la columna NOMBRE"; return; }

            var data = new List<QrResult>();
            var vistas = new HashSet<int>();
            int duplicadas = 0;
            foreach (var row in hoja.RowsUsed().Where(r => r.RowNumber() > enc.RowNumber()))
            {
                if (!int.TryParse(row.Cell(colClave).GetFormattedString().Trim(), out int clave)) continue;
                var nombre = Regex.Replace(row.Cell(colNombre).GetString() ?? "", @"\s+", " ").Trim();
                if (string.IsNullOrWhiteSpace(nombre)) continue;
                if (!vistas.Add(clave)) { duplicadas++; continue; }

                var entrega = Regex.Replace(row.Cell(colEntrega).GetString() ?? "", @"\s+", " ").Trim().ToUpperInvariant();
                data.Add(new QrResult
                {
                    Nomina = clave,
                    Codigo = clave.ToString(),
                    CodigoBarras = clave.ToString(),
                    Nombre = nombre,
                    Supervisor = colPuesto > 0 ? row.Cell(colPuesto).GetString().Trim() : "",
                    Departamento = colPuesto > 0 ? row.Cell(colPuesto).GetString().Trim() : "",
                    Entrega = string.IsNullOrEmpty(entrega) ? "COBIJA" : entrega,
                    TieneDerechoAUtiles = true,   // todos están en lista: sin alertas de "sin derecho"
                    ExamenMedico = true,
                    CantidadPaquetes = 1,
                    FileName = fileName,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            if (data.Count == 0) { StatusMessage = "❌ No se encontraron empleados válidos en el archivo"; return; }

            _asistenciaFilePath = _asistenciaCobijasPath;
            await CargarAsistencia(data);

            Invitados.Clear();
            foreach (var item in data.OrderBy(i => i.Nombre))
                Invitados.Add(item);

            StatusMessage = $"✅ {Invitados.Count} empleados cargados (entrega de cobijas) | {data.Count(x => x.Asistio)} ya entregadas" +
                            (duplicadas > 0 ? $" | {duplicadas} clave(s) duplicada(s) omitida(s)" : "");
            ActualizarEstadisticas();
            FiltrarInvitados();
        }

        // Padrón de una sola hoja para la rifa: la CLAVE (nómina) es lo que codifica la credencial.
        // Usa su propio archivo de asistencia para no mezclarse con el de útiles.
        private async Task CargarPadronRifa(XLWorkbook workbook, string fileName)
        {
            var hoja = workbook.Worksheets.FirstOrDefault();
            if (hoja == null)
            {
                StatusMessage = "❌ El archivo no contiene hojas";
                return;
            }

            // Localizar encabezados por nombre (no por posición)
            var encabezado = hoja.RowsUsed().FirstOrDefault(r =>
                r.CellsUsed().Any(c => c.GetString().Trim().Equals("CLAVE", StringComparison.OrdinalIgnoreCase)));
            if (encabezado == null)
            {
                StatusMessage = "❌ Formato no reconocido: se esperaba una columna CLAVE (o las hojas de útiles escolares)";
                return;
            }

            int Col(params string[] nombres)
            {
                var c = encabezado.CellsUsed().FirstOrDefault(x =>
                    nombres.Any(n => x.GetString().Trim().Equals(n, StringComparison.OrdinalIgnoreCase)));
                return c?.Address.ColumnNumber ?? 0;
            }

            int colClave = Col("CLAVE");
            int colNombre = Col("NOMBRE COMPLETO", "NOMBRE");
            int colPuesto = Col("PUESTO");
            int colDepto = Col("DEPARTAMENTO");
            if (colNombre == 0)
            {
                StatusMessage = "❌ Formato no reconocido: falta la columna NOMBRE COMPLETO";
                return;
            }

            var data = new List<QrResult>();
            var vistas = new HashSet<int>();
            int duplicadas = 0;

            foreach (var row in hoja.RowsUsed().Where(r => r.RowNumber() > encabezado.RowNumber()))
            {
                var claveTxt = row.Cell(colClave).GetFormattedString().Trim();
                var nombre = Regex.Replace(row.Cell(colNombre).GetString() ?? "", @"\s+", " ").Trim();

                if (!int.TryParse(claveTxt, out int clave) || string.IsNullOrWhiteSpace(nombre))
                    continue;

                if (!vistas.Add(clave)) { duplicadas++; continue; }

                data.Add(new QrResult
                {
                    Nomina = clave,
                    Codigo = clave.ToString(),
                    CodigoBarras = clave.ToString(),
                    Nombre = nombre,
                    Supervisor = colPuesto > 0 ? row.Cell(colPuesto).GetString().Trim() : "",
                    Departamento = colDepto > 0 ? row.Cell(colDepto).GetString().Trim() : "",
                    EsRifa = true,
                    EsParticipante = true,
                    TieneDerechoAUtiles = true,   // todos están en lista: sin alertas de "sin derecho"
                    ExamenMedico = true,
                    FileName = fileName,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            if (data.Count == 0)
            {
                StatusMessage = "❌ No se encontraron empleados válidos en el archivo";
                return;
            }

            _asistenciaFilePath = _asistenciaRifaPath;
            await CargarAsistencia(data);

            Invitados.Clear();
            foreach (var item in data.OrderBy(i => i.Nombre))
                Invitados.Add(item);

            StatusMessage = $"✅ {Invitados.Count} empleados cargados (rifa)" +
                            (duplicadas > 0 ? $" | {duplicadas} clave(s) duplicada(s) omitida(s)" : "");
            ActualizarEstadisticas();
            FiltrarInvitados();
            await AsegurarLectorAsync();
            if (LectorActual != "") StatusMessage += $" | {TextoLector}";
        }

        private async Task CargarExcelDESPENSA()
        {
            try
            {
                IsLoading = true;
                StatusMessage = "Cargando archivo Excel...";

                var resultado = await FilePicker.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona el archivo Excel",
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.macOS,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.Android,  new[] { "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" } },
                { DevicePlatform.iOS,      new[] { "org.openxmlformats.spreadsheetml.sheet" } }
            })
                });

                if (resultado != null)
                {
                    using var stream = await resultado.OpenReadAsync();
                    using var workbook = new XLWorkbook(stream);

                    var hojaTodoPersonal = workbook.Worksheet("TODO EL PERSONAL DE PLANTA");
                    var hojaConDespensa = workbook.Worksheet("CON DERECHO A DESPENSA");
                    var hojaRetenerDespensa = workbook.Worksheet("PARA RETENER DESPENSA");

                    if (hojaTodoPersonal == null || hojaConDespensa == null)
                    {
                        StatusMessage = "❌ Error: No se encontraron las hojas requeridas en el Excel";
                        return;
                    }

                    // ========== CAMBIO 1: Usar HashSet<int> para nóminas ==========
                    // Códigos con derecho pleno (usando nómina)
                    var nominasConDespensa = new HashSet<int>();
                    foreach (var row in hojaConDespensa.RowsUsed().Skip(1))
                    {
                        var nomina = row.Cell(1).GetValue<int>();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(nombre) && !nombre.ToUpper().Contains("NOMBRE"))
                            nominasConDespensa.Add(nomina);
                    }

                    // Códigos con retención (usando nómina)
                    var nominasRetencion = new HashSet<int>();
                    if (hojaRetenerDespensa != null)
                    {
                        foreach (var row in hojaRetenerDespensa.RowsUsed().Skip(1))
                        {
                            var nomina = row.Cell(1).GetValue<int>();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(nombre) && !nombre.ToUpper().Contains("NOMBRE"))
                                nominasRetencion.Add(nomina);
                        }
                    }

                    // ========== FIN CAMBIO ==========

                    var data = new List<QrResult>();
                    foreach (var row in hojaTodoPersonal.RowsUsed().Skip(1))
                    {
                        try
                        {
                            var nomina = row.Cell(1).GetValue<int>();
                            var codigo = row.Cell(2).GetFormattedString().Trim();
                            var codigoBarras = row.Cell(3).GetFormattedString().Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            var supervisor = row.Cell(5).GetString()?.Trim();
                            var departamento = row.Cell(6).GetString()?.Trim();

                            if (string.IsNullOrWhiteSpace(nombre) ||
                                nombre.ToUpper().Contains("NOMBRE") ||
                                codigoBarras?.ToUpper().Contains("CODIGO") == true)
                                continue;

                            // ========== CAMBIO 2: Usar nómina para las comparaciones ==========
                            bool tieneDerecho = nominasConDespensa.Contains(nomina) || nominasRetencion.Contains(nomina);
                            bool examenMedicoOk = !nominasRetencion.Contains(nomina);
                            bool retencionPendiente = nominasRetencion.Contains(nomina);
                            // ========== FIN CAMBIO ==========

                            data.Add(new QrResult
                            {
                                Nomina = nomina,
                                Codigo = codigo,
                                CodigoBarras = codigoBarras,
                                Nombre = nombre,
                                Supervisor = supervisor,
                                Departamento = departamento,
                                ExamenMedico = examenMedicoOk,
                                TieneDerechoADespensa = tieneDerecho,
                                RetencionPendiente = retencionPendiente,
                                FileName = resultado.FileName,
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                            });
                        }
                        catch { continue; }
                    }

                    await CargarAsistencia(data);

                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Nombre))
                        Invitados.Add(item);

                    var conDespensa = data.Count(x => x.TieneDerechoADespensa);
                    var sinDespensa = data.Count(x => !x.TieneDerechoADespensa);
                    var pendientesMedico = data.Count(x => x.RetencionPendiente);
                    StatusMessage = $"✅ {Invitados.Count} empleados cargados | Con despensa: {conDespensa} | Sin despensa: {sinDespensa} | Pendientes médico: {pendientesMedico}";
                    FiltrarInvitados();
                }
            }
            catch (Exception ex) { StatusMessage = $"❌ Error: {ex.Message}"; }
            finally { IsLoading = false; }
        }
        private async Task CargarExcelOG()
        {
            try
            {
                IsLoading = true;
                StatusMessage = "Cargando archivo Excel...";

                var resultado = await FilePicker.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona el archivo Excel",
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.macOS,    new[] { ".xlsx", ".xls" } },
                { DevicePlatform.Android,  new[] { "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" } },
                { DevicePlatform.iOS,      new[] { "org.openxmlformats.spreadsheetml.sheet" } }
            })
                });

                if (resultado != null)
                {
                    using var stream = await resultado.OpenReadAsync();
                    using var workbook = new XLWorkbook(stream);

                    // Nombres actualizados de las hojas
                    var hojaTodoPersonal = workbook.Worksheet("TODO EL PERSONAL DE PLANTA");
                    var hojaConDespensa = workbook.Worksheet("CON DERECHO A DESPENSA");
                    var hojaRetenerDespensa = workbook.Worksheet("PARA RETENER DESPENSA");

                    if (hojaTodoPersonal == null || hojaConDespensa == null)
                    {
                        StatusMessage = "❌ Error: No se encontraron las hojas requeridas en el Excel";
                        return;
                    }

                    // Códigos con derecho pleno
                    var codigosConDespensa = new HashSet<string>();
                    foreach (var row in hojaConDespensa.RowsUsed().Skip(1))
                    {
                        // CAMBIO: GetString() → GetFormattedString()
                        var cb = row.Cell(3).GetFormattedString().Trim();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(cb) &&
                            !cb.ToUpper().Contains("CODIGO") &&
                            !string.IsNullOrWhiteSpace(nombre) &&
                            !nombre.ToUpper().Contains("NOMBRE"))
                            codigosConDespensa.Add(cb);
                    }

                    // Códigos con retención
                    var codigosRetencion = new HashSet<string>();
                    if (hojaRetenerDespensa != null)
                    {
                        foreach (var row in hojaRetenerDespensa.RowsUsed().Skip(1))
                        {
                            // CAMBIO: GetString() → GetFormattedString()
                            var cb = row.Cell(3).GetFormattedString().Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(cb) &&
                                !cb.ToUpper().Contains("CODIGO") &&
                                !string.IsNullOrWhiteSpace(nombre) &&
                                !nombre.ToUpper().Contains("NOMBRE"))
                                codigosRetencion.Add(cb);
                        }
                    }

                    #region CARGAR LA INFORMACION DE LOS EMPLEADOS
                    // Códigos con derecho pleno
                    /*var codigosConDespensa = new HashSet<string>();
                    foreach (var row in hojaConDespensa.RowsUsed().Skip(1))
                    {
                        var cb = row.Cell(3).GetString()?.Trim();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(cb) &&
                            !cb.ToUpper().Contains("CODIGO") &&
                            !string.IsNullOrWhiteSpace(nombre) &&
                            !nombre.ToUpper().Contains("NOMBRE"))
                            codigosConDespensa.Add(cb);
                    }

                    // Códigos con derecho pero con retención por examen médico pendiente
                    var codigosRetencion = new HashSet<string>();
                    if (hojaRetenerDespensa != null)
                    {
                        foreach (var row in hojaRetenerDespensa.RowsUsed().Skip(1))
                        {
                            var cb = row.Cell(3).GetString()?.Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(cb) &&
                                !cb.ToUpper().Contains("CODIGO") &&
                                !string.IsNullOrWhiteSpace(nombre) &&
                                !nombre.ToUpper().Contains("NOMBRE"))
                                codigosRetencion.Add(cb);
                        }
                    }*/
                    #endregion

                    var data = new List<QrResult>();
                    foreach (var row in hojaTodoPersonal.RowsUsed().Skip(1))
                    {
                        try
                        {
                            var nomina = row.Cell(1).GetValue<int>();
                            var codigo = row.Cell(2).GetFormattedString().Trim();
                            var codigoBarras = row.Cell(3).GetFormattedString().Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            var supervisor = row.Cell(5).GetString()?.Trim();
                            var departamento = row.Cell(6).GetString()?.Trim();

                            // Ya no existe columna 7 de examen médico; se deriva de las listas
                            if (string.IsNullOrWhiteSpace(nombre) ||
                                nombre.ToUpper().Contains("NOMBRE") ||
                                codigoBarras?.ToUpper().Contains("CODIGO") == true)
                                continue;

                            bool tieneDerecho = codigosConDespensa.Contains(codigoBarras) || codigosRetencion.Contains(codigoBarras);
                            bool examenMedicoOk = !codigosRetencion.Contains(codigoBarras);

                            data.Add(new QrResult
                            {
                                Nomina = nomina,
                                Codigo = codigo,
                                CodigoBarras = codigoBarras,
                                Nombre = nombre,
                                Supervisor = supervisor,
                                Departamento = departamento,
                                ExamenMedico = examenMedicoOk,
                                TieneDerechoADespensa = tieneDerecho,
                                // Propiedad opcional para indicar si requiere forzar registro
                                // (pendiente de examen médico)
                                RetencionPendiente = codigosRetencion.Contains(codigoBarras),
                                FileName = resultado.FileName,
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                            });
                        }
                        catch { continue; }
                    }

                    await CargarAsistencia(data);

                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Nombre))
                        Invitados.Add(item);

                    var conDespensa = data.Count(x => x.TieneDerechoADespensa);
                    var sinDespensa = data.Count(x => !x.TieneDerechoADespensa);
                    var pendientesMedico = data.Count(x => x.RetencionPendiente);
                    StatusMessage = $"✅ {Invitados.Count} empleados cargados | Con despensa: {conDespensa} | Sin despensa: {sinDespensa} | Pendientes médico: {pendientesMedico}";
                    FiltrarInvitados();
                }
            }
            catch (Exception ex) { StatusMessage = $"❌ Error: {ex.Message}"; }
            finally { IsLoading = false; }
        }
        private async Task CargarExcelLEGACY()
        {
            try
            {
                IsLoading = true;
                StatusMessage = "Cargando archivo Excel...";

                var resultado = await FilePicker.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona el archivo Excel",
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                    {
                        { DevicePlatform.WinUI,    new[] { ".xlsx", ".xls" } },
                        { DevicePlatform.macOS,    new[] { ".xlsx", ".xls" } },
                        { DevicePlatform.Android,  new[] { "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" } },
                        { DevicePlatform.iOS,      new[] { "org.openxmlformats.spreadsheetml.sheet" } }
                    })
                });

                if (resultado != null)
                {
                    using var stream = await resultado.OpenReadAsync();
                    using var workbook = new XLWorkbook(stream);

                    var hojaTodoPersonal = workbook.Worksheet("TODO EL PERSONAL DE PLANTA ");
                    var hojaConDespensa = workbook.Worksheet("PERSONAL CON DERECHO A DESPENSA");

                    if (hojaTodoPersonal == null || hojaConDespensa == null)
                    {
                        StatusMessage = "❌ Error: No se encontraron las hojas requeridas en el Excel";
                        return;
                    }

                    var codigosConDespensa = new HashSet<string>();
                    foreach (var row in hojaConDespensa.RowsUsed().Skip(1))
                    {
                        var cb = row.Cell(3).GetFormattedString()?.Trim();
                        var nombre = row.Cell(4).GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(cb) &&
                            !cb.ToUpper().Contains("CODIGO") &&
                            !string.IsNullOrWhiteSpace(nombre) &&
                            !nombre.ToUpper().Contains("NOMBRE"))
                            codigosConDespensa.Add(cb);
                    }

                    var data = new List<QrResult>();
                    foreach (var row in hojaTodoPersonal.RowsUsed().Skip(1))
                    {
                        try
                        {
                            var nomina = row.Cell(0).GetValue<int>();
                            //var codigo = row.Cell(2).GetString()?.Trim();
                            //var codigoBarras = row.Cell(3).GetString()?.Trim();
                            var codigo = row.Cell(2).GetFormattedString().Trim();
                            var codigoBarras = row.Cell(3).GetFormattedString().Trim();
                            var nombre = row.Cell(4).GetString()?.Trim();
                            var supervisor = row.Cell(5).GetString()?.Trim();
                            var departamento = row.Cell(6).GetString()?.Trim();
                            var examenMedico = row.Cell(7).GetString()?.Trim().ToUpper() == "OK";

                            if (string.IsNullOrWhiteSpace(nombre) ||
                                nombre.ToUpper().Contains("NOMBRE") ||
                                codigoBarras?.ToUpper().Contains("CODIGO") == true)
                                continue;

                            data.Add(new QrResult
                            {
                                Nomina = nomina,
                                Codigo = codigo,
                                CodigoBarras = codigoBarras,
                                Nombre = nombre,
                                Supervisor = supervisor,
                                Departamento = departamento,
                                ExamenMedico = examenMedico,
                                TieneDerechoADespensa = codigosConDespensa.Contains(codigoBarras),
                                FileName = resultado.FileName,
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                            });
                        }
                        catch { continue; }
                    }

                    await CargarAsistencia(data);

                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Nombre))
                        Invitados.Add(item);

                    var conDespensa = data.Count(x => x.TieneDerechoADespensa);
                    var sinDespensa = data.Count(x => !x.TieneDerechoADespensa);
                    StatusMessage = $"✅ {Invitados.Count} empleados cargados | Con despensa: {conDespensa} | Sin despensa: {sinDespensa}";
                    FiltrarInvitados();
                }
            }
            catch (Exception ex) { StatusMessage = $"❌ Error: {ex.Message}"; }
            finally { IsLoading = false; }
        }

        // ════════════════════════════════════════════════════════════════
        //  SCANNER
        // ════════════════════════════════════════════════════════════════
        private string LimpiarCodigoEscaneado(string codigo)
        {
            if (string.IsNullOrWhiteSpace(codigo))
                return string.Empty;

            codigo = codigo.Trim();

            var chars = new[] { '\n', '\r', '\t', '\0', (char)3, (char)4 };
            foreach (var c in chars)
                codigo = codigo.Replace(c.ToString(), "");

            string[] prefijos = { "]C1", "]A0", "]E0", "[)>" };
            foreach (var p in prefijos)
                if (codigo.StartsWith(p))
                    codigo = codigo.Substring(p.Length);

            return codigo.Trim();
        }
        private string NormalizarCodigo(string valor)
        {
            if (string.IsNullOrWhiteSpace(valor))
                return "";

            valor = valor.Replace("*", "").Trim();

            valor = valor.TrimStart('0');

            if (string.IsNullOrEmpty(valor))
                valor = "0";

            return valor;
        }
        private QrResult BuscarEmpleado(string codigo)
        {
            if (string.IsNullOrWhiteSpace(codigo))
                return null;

            codigo = NormalizarCodigo(codigo);

            return Invitados.FirstOrDefault(i =>
                NormalizarCodigo(i.CodigoBarras) == codigo ||
                NormalizarCodigo(i.Codigo) == codigo ||
                NormalizarCodigo(i.Nomina.ToString()) == codigo
            );
        }

        [RelayCommand]
        private async Task ProcesarCodigoResultado(string resultado)
        {
            try
            {
                IsScanning = false;
                EsRegistroDuplicado = false;
                InvitadoSeleccionado = null; // no mostrar al empleado anterior si este registro no procede

                var codigo = LimpiarCodigoEscaneado(resultado);
                var empleado = BuscarEmpleado(codigo);

                if (empleado == null)
                {
                    StatusMessage = $"❌ Empleado no encontrado: {codigo}";
                    return;
                }

                if (empleado.Asistio)
                {
                    EsRegistroDuplicado = true;
                    Vibration.Vibrate(TimeSpan.FromMilliseconds(50));

                    await Application.Current.MainPage.DisplayAlert(
                       "⚠️ REGISTRO DUPLICADO",
                       (!string.IsNullOrEmpty(empleado.Entrega) ? $"El empleado ya recibió su {empleado.Entrega.ToLower()}:" : empleado.EsRifa ? "El empleado ya confirmó su asistencia:" : "El empleado ya recogió sus útiles escolares:") + "\n\n" +
                       $"👤 {empleado.Nombre}\n" +
                       $"🏢 {empleado.Departamento}\n" +
                       $"📋 Nómina: {empleado.Nomina}\n" +
                       $"🕐 Hora de registro: {empleado.HoraCheckIn:HH:mm:ss}\n\n" +
                       (!string.IsNullOrEmpty(empleado.Entrega) ? "No se permite doble entrega." : empleado.EsRifa ? "Ya está registrado." : "No se permite doble entrega."),
                       "ENTENDIDO");

                    StatusMessage = $"⚠️ DUPLICADO: {empleado.Nombre} ya registró a las {empleado.HoraCheckIn:HH:mm:ss}";
                    InvitadoSeleccionado = null;
                    return;
                }

                #region VALIDACIÓN DE NIVELES ESCOLARES (PRIMARIA / PREESCOLAR)
                bool esPrimaria = empleado.AplicaPrimaria;
                bool esPreescolar = empleado.AplicaPreescolar;

                // Opcional: Aviso si aplica para ambos niveles
                if (esPrimaria && esPreescolar)
                {
                    await Application.Current.MainPage.DisplayAlert(
                        "🎒 BENEFICIO DOBLE",
                        $"El empleado:\n\n👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        "Tiene derecho a paquetes de útiles para **PRIMARIA y PREESCOLAR**.\n\n" +
                        "Asegúrate de entregar ambos paquetes correspondientes.",
                        "OK, Entendido");
                }
                #endregion

                // Despensa con examen médico pendiente (hoja PARA RETENER DESPENSA)
                if (empleado.EsDespensa && !empleado.ExamenMedico)
                {
                    bool entregar = await Application.Current.MainPage.DisplayAlert(
                        "⚠️ EXAMEN MÉDICO PENDIENTE",
                        $"👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        "Tiene derecho a despensa, pero tiene un trámite pendiente con Servicio Médico.\n\n¿Entregar de todos modos?",
                        "Sí, entregar", "No, retener");

                    if (!entregar)
                    {
                        StatusMessage = $"⛔ Despensa retenida: {empleado.Nombre} (examen médico pendiente)";
                        return;
                    }

                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    empleado.RegistroForzado = true;

                    await GuardarAsistencia();
                    ActualizarEstadisticas();
                    InvitadoSeleccionado = empleado;
                    StatusMessage = $"⚠️ {empleado.Nombre} | Entregar: 1 DESPENSA (examen médico pendiente — FORZADO)";
                    Vibration.Vibrate(TimeSpan.FromMilliseconds(200));
                    FiltrarInvitados();
                    return;
                }

                #region VALIDACIÓN DE DERECHO A ÚTILES
                // CORRECCIÓN: Usar 'TieneDerechoAUtiles' en lugar de 'TieneDerechoADespensa'
                if (!empleado.TieneDerechoAUtiles)
                {
                    bool continuar = await Application.Current.MainPage.DisplayAlert(
                        empleado.EsDespensa ? "⚠️ SIN DERECHO A DESPENSA" : "⚠️ SIN DERECHO A ÚTILES ESCOLARES",
                        $"El empleado:\n\n👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        (empleado.EsDespensa ? "NO aparece en la lista CON DERECHO A DESPENSA." : "NO aparece en las listas de Primaria ni Preescolar.") +
                        "\n\n¿Deseas registrar la entrega de todos modos?",
                        "Sí, registrar", "No, cancelar");

                    if (!continuar)
                    {
                        StatusMessage = $"⛔ Entrega cancelada para {empleado.Nombre}";
                        return;
                    }

                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    empleado.RegistroForzado = true;

                    await GuardarAsistencia();
                    ActualizarEstadisticas();

                    StatusMessage = $"⚠️ {empleado.Nombre} registrado (SIN DERECHO{(empleado.EsDespensa ? " A DESPENSA" : " A ÚTILES")} — FORZADO)";
                }
                else
                {
                    // SI TIENE DERECHO (Aquí entra tu empleado de Preescolar correctamente)
                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    if (empleado.EsRifa && empleado.EsParticipante && empleado.Boleto == 0) await AsegurarLectorAsync();
                    AsignarBoleto(empleado);

                    await GuardarAsistencia();
                    ActualizarEstadisticas();

                    string detalleNivel = "";
                    if (esPrimaria && esPreescolar) detalleNivel = "PRIMARIA Y PREESCOLAR";
                    else if (esPrimaria) detalleNivel = "PRIMARIA";
                    else if (esPreescolar) detalleNivel = "PREESCOLAR";

                    //StatusMessage = $"✅ {empleado.Nombre} | {empleado.Departamento} | ÚTILES: {detalleNivel}";
                    StatusMessage = !string.IsNullOrEmpty(empleado.Entrega)
                        ? $"✅ {empleado.Nombre} | Entregar: 1 {empleado.Entrega}"
                        : empleado.EsRifa
                        ? (empleado.EsParticipante
                            ? $"✅ Asistencia confirmada: {empleado.Nombre} | Boleto No. {empleado.Boleto}"
                            : $"✅ Asistencia confirmada: {empleado.Nombre} | NO participa en la rifa")
                        : $"✅ {empleado.Nombre} | Entregar: {empleado.CantidadPaquetes} paquete(s) de {detalleNivel}";
                }
                #endregion

                InvitadoSeleccionado = empleado;

                Vibration.Vibrate(TimeSpan.FromMilliseconds(200));

                FiltrarInvitados();
            }
            catch (Exception ex)
            {
                StatusMessage = $"❌ Error: {ex.Message}";
            }
        }
        private async Task ProcesarCodigoResultadoDESPENSA(string resultado)
        {
            try
            {
                IsScanning = false;
                EsRegistroDuplicado = false;

                var codigo = LimpiarCodigoEscaneado(resultado);
                var empleado = BuscarEmpleado(codigo);

                if (empleado == null)
                {
                    StatusMessage = $"❌ Empleado no encontrado: {codigo}";
                    return;
                }

                if (empleado.Asistio)
                {
                    EsRegistroDuplicado = true;
                    Vibration.Vibrate(TimeSpan.FromMilliseconds(50));

                    await Application.Current.MainPage.DisplayAlert(
               "⚠️ REGISTRO DUPLICADO",
               $"El empleado ya registró su asistencia:\n\n" +
               $"👤 {empleado.Nombre}\n" +
               $"🏢 {empleado.Departamento}\n" +
               $"📋 Nómina: {empleado.Nomina}\n" +
               $"🕐 Hora de registro: {empleado.HoraCheckIn:HH:mm:ss}\n\n" +
               "No se permite doble registro.",
               "ENTENDIDO");

                    StatusMessage = $"⚠️ DUPLICADO: {empleado.Nombre} ya registró a las {empleado.HoraCheckIn:HH:mm:ss}";
                    InvitadoSeleccionado = null;
                    return;
                }

                #region EXAMEN MEDICO
                if (!empleado.ExamenMedico)
                {
                    bool continuar = await Application.Current.MainPage.DisplayAlert(
                        "⚠️ EXAMEN MÉDICO PENDIENTE",
                        $"El empleado:\n\n👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        "NO ha realizado su examen médico anual.\n\n" +
                        "Este personal SÍ tiene derecho a despensa, sin embargo tiene un trámite pendiente con Servicio Médico.\n\n" +
                        "¿Deseas forzar el registro?",
                        "Sí, registrar", "No, cancelar");

                    if (!continuar)
                    {
                        StatusMessage = $"⛔ Registro cancelado para {empleado.Nombre} (Examen médico pendiente)";
                        return;
                    }

                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    empleado.RegistroForzado = true;

                    await GuardarAsistencia();
                    ActualizarEstadisticas();

                    StatusMessage = $"⚠️ {empleado.Nombre} registrado (EXAMEN MÉDICO PENDIENTE — FORZADO)";

                    InvitadoSeleccionado = empleado;

                    Vibration.Vibrate(TimeSpan.FromMilliseconds(200));

                    FiltrarInvitados();
                    return; // 🔴 IMPORTANTE: cortar flujo para que no siga a otras validaciones
                }
                #endregion


                if (!empleado.TieneDerechoADespensa)
                {
                    bool continuar = await Application.Current.MainPage.DisplayAlert(
                        "⚠️ SIN DERECHO A DESPENSA",
                        $"El empleado:\n\n👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        "NO tiene derecho a recibir despensa.\n\n¿Deseas registrar su asistencia de todos modos?",
                        "Sí, registrar", "No, cancelar");

                    if (!continuar)
                    {
                        StatusMessage = $"⛔ Check-in cancelado para {empleado.Nombre}";
                        return;
                    }

                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    empleado.RegistroForzado = true;

                    await GuardarAsistencia();
                    ActualizarEstadisticas();

                    StatusMessage = $"⚠️ {empleado.Nombre} registrado (SIN DERECHO — FORZADO)";
                }
                else
                {
                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;

                    await GuardarAsistencia();
                    ActualizarEstadisticas();

                    StatusMessage = $"✅ {empleado.Nombre} | {empleado.Departamento} | CON DERECHO";
                }

                InvitadoSeleccionado = empleado;

                Vibration.Vibrate(TimeSpan.FromMilliseconds(200));

                FiltrarInvitados();
            }
            catch (Exception ex)
            {
                StatusMessage = $"❌ Error: {ex.Message}";
            }
        }
        private string LimpiarCodigoEscaneadoOG(string codigo)
        {
            if (string.IsNullOrWhiteSpace(codigo)) return string.Empty;
            var chars = new[] { '\n', '\r', '\t', '\0', (char)3, (char)4 };
            var limpio = codigo.Trim();
            foreach (var c in chars) limpio = limpio.Replace(c.ToString(), "");
            foreach (var p in new[] { "]C1", "]A0", "]E0", "[)>" })
                if (limpio.StartsWith(p)) limpio = limpio.Substring(p.Length);
            return limpio.Trim();
        }

        private QrResult? BuscarEmpleadoOG(string codigo)
        {
            if (string.IsNullOrWhiteSpace(codigo)) { return null; }
            var emp = Invitados.FirstOrDefault(i => i.CodigoBarras == codigo || i.Codigo == codigo || i.Nomina.ToString() == codigo);
            if (emp != null) { return emp; }
            var sin = codigo.Replace("*", "");
            emp = Invitados.FirstOrDefault(i => i.CodigoBarras?.Replace("*", "") == sin || i.Codigo?.Replace("*", "") == sin);
            if (emp != null) { return emp; }
            emp = Invitados.FirstOrDefault(i => codigo.Contains(i.CodigoBarras?.Replace("*", "") ?? "") || codigo.Contains(i.Codigo?.Replace("*", "") ?? "") || codigo.Contains(i.Nomina.ToString()));
            if (emp != null) return emp;
            return Invitados.FirstOrDefault(i =>
                i.CodigoBarras?.Contains(codigo) == true ||
                i.Codigo?.Contains(codigo) == true);
        }

        [RelayCommand]
        private async Task ProcesarCodigoResultadoOG(string resultado)
        {
            try
            {
                IsScanning = false;
                var codigo = LimpiarCodigoEscaneado(resultado);
                var empleado = BuscarEmpleado(codigo);

                if (empleado == null)
                {
                    StatusMessage = $"❌ Empleado no encontrado: {codigo}";
                    return;
                }

                if (!empleado.TieneDerechoADespensa)
                {
                    bool continuar = await Application.Current.MainPage.DisplayAlert(
                        "⚠️ SIN DERECHO A DESPENSA",
                        $"El empleado:\n\n👤 {empleado.Nombre}\n🏢 {empleado.Departamento}\n📋 Nómina: {empleado.Nomina}\n\n" +
                        "NO tiene derecho a recibir despensa.\n\n¿Deseas registrar su asistencia de todos modos?",
                        "Sí, registrar", "No, cancelar");

                    if (!continuar)
                    {
                        StatusMessage = $"⛔ Check-in cancelado para {empleado.Nombre}";
                        return;
                    }
                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    empleado.RegistroForzado = true;
                    await GuardarAsistencia();
                    ActualizarEstadisticas();
                    StatusMessage = $"⚠️ {empleado.Nombre} registrado (SIN DERECHO — FORZADO)";
                }
                else
                {
                    if (empleado.Asistio)
                    {
                        StatusMessage = $"⚠️ {empleado.Nombre} ya registró a las {empleado.HoraCheckIn:HH:mm}";
                        InvitadoSeleccionado = empleado;
                        return;
                    }
                    empleado.Asistio = true;
                    empleado.HoraCheckIn = DateTime.Now;
                    await GuardarAsistencia();
                    ActualizarEstadisticas();
                    StatusMessage = $"✅ {empleado.Nombre} | {empleado.Departamento} | CON DERECHO";
                }

                InvitadoSeleccionado = empleado;
                Vibration.Vibrate(TimeSpan.FromMilliseconds(200));
                FiltrarInvitados();
            }
            catch (Exception ex) { StatusMessage = $"❌ Error: {ex.Message}"; }
        }

        [RelayCommand] private async Task EscanearQR() { IsScanning = true; StatusMessage = "Escaneando..."; }

        // ════════════════════════════════════════════════════════════════
        //  PERSISTENCIA
        // ════════════════════════════════════════════════════════════════
        private async Task GuardarAsistencia()
        {
            try
            {
                var data = Invitados.Where(i => i.Asistio)
                    .ToDictionary(i => i.Nomina, i => new
                    {
                        Hora = i.HoraCheckIn ?? DateTime.Now,
                        Forzado = i.RegistroForzado,
                        Boleto = i.Boleto
                    });
                await File.WriteAllTextAsync(_asistenciaFilePath,
                    JsonConvert.SerializeObject(data, Formatting.Indented));
            }
            catch { }
        }

        // Boleto consecutivo en orden de llegada; nunca reutiliza un número ya asignado.
        private void AsignarBoleto(QrResult empleado)
        {
            if (!empleado.EsRifa || !empleado.EsParticipante || empleado.Boleto > 0) return;
            var n = (Invitados.Count == 0 ? 0 : Invitados.Max(i => i.Boleto)) + 1;
            // Con dos lectores: A usa solo impares y B solo pares, así nunca se repite un número entre equipos.
            int paridad = LectorActual == "A" ? 1 : LectorActual == "B" ? 0 : -1;
            if (paridad >= 0) while (n % 2 != paridad) n++;
            empleado.Boleto = n;
        }

        // ── Configuración de lectores (1 o 2 equipos registrando al mismo tiempo) ──
        private const string PrefLector = "rifa_lector"; // "U" único, "A" impares, "B" pares
        private string LectorActual => Preferences.Default.Get(PrefLector, "");
        private string SufijoLector => LectorActual == "A" || LectorActual == "B" ? "_Lector" + LectorActual : "";
        private string TextoLector => LectorActual == "A" ? "Lector A (boletos impares)"
                                   : LectorActual == "B" ? "Lector B (boletos pares)"
                                   : LectorActual == "U" ? "Lector único" : "";

        private async Task<bool> AsegurarLectorAsync(bool permitirCancelar = false)
        {
            if (!permitirCancelar && LectorActual != "") return true;
            const string oU = "Un solo lector (boletos 1, 2, 3…)";
            const string oA = "Lector A (boletos impares: 1, 3, 5…)";
            const string oB = "Lector B (boletos pares: 2, 4, 6…)";
            while (true)
            {
                var r = await Application.Current.MainPage.DisplayActionSheet(
                    "¿Cuántos lectores registrarán asistencia a la vez? Elige cuál es ESTE equipo",
                    permitirCancelar ? "Cancelar" : null, null, oU, oA, oB);
                if (r == oU) Preferences.Default.Set(PrefLector, "U");
                else if (r == oA) Preferences.Default.Set(PrefLector, "A");
                else if (r == oB) Preferences.Default.Set(PrefLector, "B");
                else if (permitirCancelar) return false;
                else continue;
                StatusMessage = $"✅ Configurado: {TextoLector}";
                return true;
            }
        }

        private async Task CargarAsistencia(List<QrResult> lista)
        {
            if (!File.Exists(_asistenciaFilePath)) return;
            try
            {
                var json = await File.ReadAllTextAsync(_asistenciaFilePath);
                var asistencia = JsonConvert.DeserializeObject<Dictionary<int, dynamic>>(json);
                foreach (var emp in lista)
                    if (asistencia.TryGetValue(emp.Nomina, out var d))
                    {
                        emp.Asistio = true;
                        emp.HoraCheckIn = d.Hora;
                        emp.RegistroForzado = d.Forzado;
                        emp.Boleto = (int?)d.Boleto ?? 0;
                    }
            }
            catch { }
        }

        [RelayCommand]
        private async Task CargarDatos()
        {
            try
            {
                if (File.Exists(_dataFilePath))
                {
                    var json = await File.ReadAllTextAsync(_dataFilePath);
                    var data = JsonConvert.DeserializeObject<List<QrResult>>(json);
                    await CargarAsistencia(data);
                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Data?.Nombre))
                        Invitados.Add(item);
                    StatusMessage = $"📋 {Invitados.Count} empleados cargados";
                    ActualizarEstadisticas();
                    FiltrarInvitados();
                }
                else StatusMessage = "Presiona 'Cargar' para comenzar";
            }
            catch (Exception ex) { StatusMessage = $"Error: {ex.Message}"; }
        }

        // ════════════════════════════════════════════════════════════════
        //  FILTROS Y BÚSQUEDA
        // ════════════════════════════════════════════════════════════════
        private void ActualizarListaFiltrada()
        {
            InvitadosFiltrados ??= new ObservableCollection<QrResult>();
            InvitadosFiltrados.Clear();
            if (Invitados == null) return;
            foreach (var i in Invitados) InvitadosFiltrados.Add(i);
        }

        private void FiltrarInvitados()
        {
            try
            {
                if (Invitados == null || Invitados.Count == 0)
                {
                    InvitadosFiltrados?.Clear();
                    return;
                }
                InvitadosFiltrados ??= new ObservableCollection<QrResult>();

                IEnumerable<QrResult> r = FiltroSeleccionado switch
                {
                    "Presentes" => Invitados.Where(i => i.Asistio),
                    "Ausentes" => Invitados.Where(i => !i.Asistio),
                    _ => Invitados
                };

                if (!string.IsNullOrWhiteSpace(TextoBusqueda))
                {
                    var q = TextoBusqueda.ToLower();
                    r = r.Where(i =>
                        i.Nombre?.ToLower().Contains(q) == true ||
                        i.Departamento?.ToLower().Contains(q) == true ||
                        i.Supervisor?.ToLower().Contains(q) == true ||
                        i.Nomina.ToString().Contains(q) ||
                        i.CodigoBarras?.ToLower().Contains(q) == true);
                }

                InvitadosFiltrados.Clear();
                foreach (var i in r.OrderBy(i => i.Nombre)) InvitadosFiltrados.Add(i);
            }
            catch (Exception ex) { Console.WriteLine($"FiltrarInvitados: {ex.Message}"); }
        }

        private void ActualizarEstadisticas()
        {
            TotalInvitados = Invitados.Count;
            TotalAsistentes = Invitados.Count(i => i.Asistio);
            double pct = TotalInvitados > 0 ? (double)TotalAsistentes / TotalInvitados * 100 : 0;
            PorcentajeAsistencia = $"{pct:F0}%";
            PorcentajeAsistenciaDecimal = $"{pct:F3}%";
        }

        [RelayCommand] private void FiltrarTodos() { FiltroSeleccionado = "Todos"; }
        [RelayCommand] private void FiltrarPresentes() { FiltroSeleccionado = "Presentes"; }
        [RelayCommand] private void FiltrarAusentes() { FiltroSeleccionado = "Ausentes"; }
        [RelayCommand] private void LimpiarBusqueda() { TextoBusqueda = string.Empty; FiltroSeleccionado = "Todos"; }
        [RelayCommand] private void LimpiarResultado() { InvitadoSeleccionado = null; StatusMessage = "Listo para escanear"; }

        [RelayCommand]
        private async Task LimpiarAplicacion()
        {
            bool ok = await Application.Current.MainPage.DisplayAlert(
                "⚠️ Limpiar Aplicación",
                "¿Estás seguro? Se eliminarán todos los datos locales.",
                "SÍ, LIMPIAR", "CANCELAR");
            if (!ok) { StatusMessage = "Operación cancelada"; return; }

            IsLoading = true;
            Invitados.Clear();
            InvitadosFiltrados?.Clear();
            if (File.Exists(_dataFilePath)) File.Delete(_dataFilePath);
            if (File.Exists(_asistenciaFilePath)) File.Delete(_asistenciaFilePath);
            InvitadoSeleccionado = null;
            MostrarDetalles = false;
            IsScanning = false;
            TextoBusqueda = string.Empty;
            FiltroSeleccionado = "Todos";
            ActualizarEstadisticas();
            Vibration.Vibrate(TimeSpan.FromMilliseconds(300));
            StatusMessage = "✅ Aplicación limpiada correctamente";
            IsLoading = false;
        }

        // ════════════════════════════════════════════════════════════════
        //  EXPORTAR REPORTE — Despacho de formatos
        // ════════════════════════════════════════════════════════════════
        [RelayCommand]
        private async Task ExportarReporte()
        {
            try
            {
                if (Invitados == null || Invitados.Count == 0)
                {
                    StatusMessage = "❌ No hay datos para exportar";
                    return;
                }

                IsLoading = true;
                StatusMessage = "Preparando reporte...";

                var opciones = new List<string>
                {
                    "📊  Excel (.xlsx) — Reporte completo con formato",
                    "📋  TXT — Reporte imprimible",
                    "📄  CSV — Datos para análisis",
                    "🔷  JSON — Datos estructurados"
                };
                if (Invitados.Any(i => i.EsDespensa))
                    opciones.Insert(0, "🛒  Entrega RH (.xlsx) — Lista con columna RECIBIDO");
                else if (Invitados.Any(i => !string.IsNullOrEmpty(i.Entrega)))
                    opciones.Insert(0, "🧣  Entrega RH (.xlsx) — Lista con columna RECIBIDO");
                if (Invitados.Any(i => i.EsRifa))
                {
                    opciones.Insert(0, "🎟️  Boletos (.xlsx) — Presentes con No. de boleto");
                    opciones.Insert(1, "🔳  QR por boleto (.zip) — Un PNG por presente");
                    opciones.Insert(2, "🌐  Participantes con boleto (.csv) — Para cargar en la web");
                    opciones.Insert(3, "📋  Asistencia Posada (.csv) — Lista completa de asistencia");
                    opciones.Insert(4, $"🔀  Lector (A / B) — Configurar este equipo{(LectorActual != "" ? " [actual: " + TextoLector + "]" : "")}");
                }

                var formato = await Application.Current.MainPage.DisplayActionSheet(
                    "Selecciona el formato de exportación",
                    "Cancelar", null, opciones.ToArray());

                if (string.IsNullOrEmpty(formato) || formato == "Cancelar")
                {
                    StatusMessage = "Exportación cancelada";
                    IsLoading = false;
                    return;
                }

                string archivo = formato switch
                {
                    var f when f.Contains("Entrega RH") => Invitados.Any(i => i.EsDespensa)
                        ? await GenerarReporteDespensa()
                        : await GenerarReporteEntrega(),
                    var f when f.Contains("Lector (A / B)") => await ConfigurarLectorMenu(),
                    var f when f.Contains("Participantes con boleto") => await GenerarCsvWeb(),
                    var f when f.Contains("Asistencia Posada") => await GenerarCsvPosada(),
                    var f when f.Contains("QR por boleto") => await GenerarQRBoletos(),
                    var f when f.Contains("Boletos") => await GenerarBoletos(),
                    var f when f.Contains("xlsx") || f.Contains("Excel") => await GenerarXLSX(),
                    var f when f.Contains("TXT") => await GenerarTXT(),
                    var f when f.Contains("CSV") => await GenerarCSV(),
                    var f when f.Contains("JSON") => await GenerarJSON(),
                    _ => string.Empty
                };

                if (!string.IsNullOrEmpty(archivo))
                {
                    await CompartirArchivo(archivo);
                    StatusMessage = "✅ Reporte exportado exitosamente";
                }
            }
            catch (Exception ex) { StatusMessage = $"❌ Error al exportar: {ex.Message}"; }
            finally { IsLoading = false; }
        }

        // Mismo formato del archivo de RH (CLAVE, NOMBRE, PUESTO, ENTREGA, RECIBIDO) con RECIBIDO = SI
        // para quienes ya recogieron, más la hora de entrega. Incluye a todos los de la lista.
        private async Task<string> GenerarReporteEntrega()
        {
            var lista = Invitados.Where(i => !string.IsNullOrEmpty(i.Entrega)).OrderBy(i => i.Nomina).ToList();
            var fecha = DateTime.Now;
            return await Task.Run(() =>
            {
                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Lista Final GAB");
                string[] enc = { "CLAVE", "NOMBRE", "PUESTO", "ENTREGA", "RECIBIDO", "HORA DE ENTREGA" };
                for (int c = 0; c < enc.Length; c++)
                {
                    var cell = ws.Cell(1, c + 1);
                    cell.Value = enc[c];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F2E4D");
                }

                int r = 2;
                foreach (var e in lista)
                {
                    ws.Cell(r, 1).Value = e.Nomina;
                    ws.Cell(r, 2).Value = e.Nombre;
                    ws.Cell(r, 3).Value = e.Supervisor;
                    ws.Cell(r, 4).Value = e.Entrega;
                    ws.Cell(r, 5).Value = e.Asistio ? "SI" : "";
                    ws.Cell(r, 6).Value = e.Asistio ? e.HoraCheckIn?.ToString("yyyy-MM-dd HH:mm:ss") ?? "" : "";
                    r++;
                }

                ws.SheetView.FreezeRows(1);
                ws.Range(1, 1, r - 1, enc.Length).SetAutoFilter();
                ws.Columns().AdjustToContents();

                var filePath = Path.Combine(FileSystem.CacheDirectory, $"Entrega_Cobijas_{fecha:yyyyMMdd_HHmm}.xlsx");
                wb.SaveAs(filePath);
                return filePath;
            });
        }

        // Toda la lista con derecho (más los forzados), con RECIBIDO = SI para quienes ya recogieron.
        private async Task<string> GenerarReporteDespensa()
        {
            var lista = Invitados.Where(i => i.TieneDerechoADespensa || i.Asistio).OrderBy(i => i.Nomina).ToList();
            var fecha = DateTime.Now;
            return await Task.Run(() =>
            {
                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Entrega despensa");
                string[] enc = { "NOMINA", "NOMBRE", "DEPARTAMENTO", "CON DERECHO", "RECIBIDO", "HORA DE ENTREGA", "OBSERVACIÓN" };
                for (int c = 0; c < enc.Length; c++)
                {
                    var cell = ws.Cell(1, c + 1);
                    cell.Value = enc[c];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F2E4D");
                }

                int r = 2;
                foreach (var e in lista)
                {
                    ws.Cell(r, 1).Value = e.Nomina;
                    ws.Cell(r, 2).Value = e.Nombre;
                    ws.Cell(r, 3).Value = e.Departamento;
                    ws.Cell(r, 4).Value = e.TieneDerechoADespensa ? "SI" : "NO";
                    ws.Cell(r, 5).Value = e.Asistio ? "SI" : "";
                    ws.Cell(r, 6).Value = e.Asistio ? e.HoraCheckIn?.ToString("yyyy-MM-dd HH:mm:ss") ?? "" : "";
                    ws.Cell(r, 7).Value = e.RegistroForzado ? "AUTORIZADO MANUALMENTE" : "";
                    r++;
                }

                ws.SheetView.FreezeRows(1);
                ws.Range(1, 1, r - 1, enc.Length).SetAutoFilter();
                ws.Columns().AdjustToContents();

                var filePath = Path.Combine(FileSystem.CacheDirectory, $"Entrega_Despensa_{fecha:yyyyMMdd_HHmm}.xlsx");
                wb.SaveAs(filePath);
                return filePath;
            });
        }

        private async Task<string> ConfigurarLectorMenu()
        {
            await AsegurarLectorAsync(true);
            return string.Empty;
        }

        // Un PNG por boleto dentro de un ZIP. El QR codifica solo "RIFA-NNNN" (sin datos personales);
        // el nombre del archivo lleva boleto y clave para poder repartirlos.
        private async Task<string> GenerarQRBoletos()
        {
            var presentes = Invitados.Where(i => i.Asistio && i.EsRifa && i.Boleto > 0)
                .OrderBy(i => i.Boleto)
                .ToList();

            if (presentes.Count == 0)
            {
                StatusMessage = "❌ Aún no hay boletos asignados";
                return string.Empty;
            }

            var fecha = DateTime.Now;
            return await Task.Run(() =>
            {
                var filePath = Path.Combine(FileSystem.CacheDirectory, $"QR_Boletos_Rifa{SufijoLector}_{fecha:yyyyMMdd_HHmm}.zip");
                if (File.Exists(filePath)) File.Delete(filePath);

                using var generador = new QRCoder.QRCodeGenerator();
                using var zip = System.IO.Compression.ZipFile.Open(filePath, System.IO.Compression.ZipArchiveMode.Create);
                foreach (var e in presentes)
                {
                    using var datos = generador.CreateQrCode($"RIFA-{e.Boleto:0000}", QRCoder.QRCodeGenerator.ECCLevel.Q);
                    var png = new QRCoder.PngByteQRCode(datos).GetGraphic(20);
                    var entrada = zip.CreateEntry($"Boleto_{e.Boleto:0000}_Clave_{e.Nomina}.png");
                    using var salida = entrada.Open();
                    salida.Write(png, 0, png.Length);
                }
                return filePath;
            });
        }

        private static string Csv(string v)
        {
            v ??= "";
            return v.Contains(",") || v.Contains("\"") || v.Contains("\n") ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }

        // CSV para cargar en el panel de la web: solo participantes presentes con boleto
        private async Task<string> GenerarCsvWeb()
        {
            var lista = Invitados.Where(i => i.Asistio && i.EsRifa && i.EsParticipante && i.Boleto > 0)
                .OrderBy(i => i.Boleto).ToList();
            if (lista.Count == 0) { StatusMessage = "❌ Aún no hay boletos asignados"; return string.Empty; }

            var sb = new StringBuilder();
            sb.AppendLine("nomina,nombre,departamento,boleto,hora_registro");
            foreach (var e in lista)
                sb.AppendLine($"{e.Nomina},{Csv(e.Nombre)},{Csv(e.Departamento)},{e.Boleto},{e.HoraCheckIn:yyyy-MM-dd HH:mm:ss}");

            var filePath = Path.Combine(FileSystem.CacheDirectory, $"Participantes_Boletos{SufijoLector}_{DateTime.Now:yyyyMMdd_HHmm}.csv");
            await File.WriteAllTextAsync(filePath, sb.ToString(), new UTF8Encoding(true));
            return filePath;
        }

        // CSV con la lista completa de asistencia a la Posada (presentes y ausentes)
        private async Task<string> GenerarCsvPosada()
        {
            var sb = new StringBuilder();
            sb.AppendLine("nomina,nombre,departamento,asistio,hora_registro,participa_rifa,boleto");
            foreach (var e in Invitados.OrderBy(i => i.Nombre))
                sb.AppendLine($"{e.Nomina},{Csv(e.Nombre)},{Csv(e.Departamento)},{(e.Asistio ? "SI" : "NO")}," +
                              $"{(e.Asistio ? e.HoraCheckIn?.ToString("yyyy-MM-dd HH:mm:ss") : "")}," +
                              $"{(e.EsParticipante ? "SI" : "NO")},{(e.Boleto > 0 ? e.Boleto.ToString() : "")}");

            var filePath = Path.Combine(FileSystem.CacheDirectory, $"Asistencia_Posada{SufijoLector}_{DateTime.Now:yyyyMMdd_HHmm}.csv");
            await File.WriteAllTextAsync(filePath, sb.ToString(), new UTF8Encoding(true));
            return filePath;
        }

        // Lista de presentes con su número de boleto (base para generar los QR)
        private async Task<string> GenerarBoletos()
        {
            var presentes = Invitados.Where(i => i.Asistio && i.EsRifa && i.EsParticipante)
                .OrderBy(i => i.Boleto == 0 ? int.MaxValue : i.Boleto)
                .ThenBy(i => i.HoraCheckIn)
                .ToList();

            if (presentes.Count == 0)
            {
                StatusMessage = "❌ Aún no hay asistentes confirmados";
                return string.Empty;
            }

            var fecha = DateTime.Now;
            return await Task.Run(() =>
            {
                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Boletos");
                string[] enc = { "BOLETO", "CLAVE", "NOMBRE COMPLETO", "PUESTO", "DEPARTAMENTO", "HORA DE REGISTRO" };
                for (int c = 0; c < enc.Length; c++)
                {
                    var cell = ws.Cell(1, c + 1);
                    cell.Value = enc[c];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontColor = XLColor.White;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F2E4D");
                }

                int r = 2;
                foreach (var e in presentes)
                {
                    ws.Cell(r, 1).Value = e.Boleto;
                    ws.Cell(r, 2).Value = e.Nomina;
                    ws.Cell(r, 3).Value = e.Nombre;
                    ws.Cell(r, 4).Value = e.Supervisor;
                    ws.Cell(r, 5).Value = e.Departamento;
                    ws.Cell(r, 6).Value = e.HoraCheckIn?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";
                    r++;
                }

                ws.SheetView.FreezeRows(1);
                ws.Range(1, 1, r - 1, enc.Length).SetAutoFilter();
                ws.Columns().AdjustToContents();

                var filePath = Path.Combine(FileSystem.CacheDirectory, $"Boletos_Rifa{SufijoLector}_{fecha:yyyyMMdd_HHmm}.xlsx");
                wb.SaveAs(filePath);
                return filePath;
            });
        }

        // ════════════════════════════════════════════════════════════════
        //  REPORTE EXCEL (.xlsx) — Formato profesional HR con ClosedXML
        // ════════════════════════════════════════════════════════════════
        private async Task<string> GenerarXLSX()
        {
            return await Task.Run(() =>
            {
                using var wb = new XLWorkbook();

                // ── Paleta corporativa ──────────────────────────────────
                var azulOscuro = XLColor.FromHtml("#0F2E4D");
                var azulMedio = XLColor.FromHtml("#1A4B7A");
                var azulClaro = XLColor.FromHtml("#DBEAFE");
                var naranja = XLColor.FromHtml("#E07B1A");
                var naranjaBg = XLColor.FromHtml("#FEF3C7");
                var verdeOscuro = XLColor.FromHtml("#15803D");
                var verdeBg = XLColor.FromHtml("#DCFCE7");
                var rojoBg = XLColor.FromHtml("#FEE2E2");
                var rojoOscuro = XLColor.FromHtml("#B91C1C");
                var grisClaro = XLColor.FromHtml("#F8FAFC");
                var grisBorde = XLColor.FromHtml("#E2E8F0");
                var grisMedio = XLColor.FromHtml("#64748B");

                var fecha = DateTime.Now;
                var asistentes = Invitados.Count(x => x.Asistio);
                var conDer = Invitados.Count(x => x.TieneDerechoADespensa);
                var sinDer = Invitados.Count(x => !x.TieneDerechoADespensa);
                var forzados = Invitados.Count(x => x.RegistroForzado);
                double pct = Invitados.Count > 0 ? (double)asistentes / Invitados.Count * 100 : 0;

                // ════════════════════════════════════════════════════
                //  HOJA 1: REPORTE DETALLADO
                // ════════════════════════════════════════════════════
                var ws = wb.Worksheets.Add("Reporte de Asistencia");
                ws.ShowGridLines = false;
                ws.PageSetup.PaperSize = XLPaperSize.LetterPaper;
                ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
                ws.PageSetup.Margins.Left = 0.5;
                ws.PageSetup.Margins.Right = 0.5;

                int fila = 1;

                // ── Bloque de encabezado corporativo ────────────────
                ws.Row(fila).Height = 14;
                fila++;

                // Empresa
                ws.Cell(fila, 1).Value = NombreEmpresa;
                ws.Range(fila, 1, fila, 10).Merge();
                var cEmpresa = ws.Cell(fila, 1);
                cEmpresa.Style.Font.Bold = true;
                cEmpresa.Style.Font.FontSize = 14;
                cEmpresa.Style.Font.FontColor = azulOscuro;
                cEmpresa.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                fila++;

                // Departamento
                ws.Cell(fila, 1).Value = DepartamentoRH;
                ws.Range(fila, 1, fila, 10).Merge();
                var cDepto = ws.Cell(fila, 1);
                cDepto.Style.Font.FontSize = 10;
                cDepto.Style.Font.FontColor = grisMedio;
                fila++;

                // Título del reporte
                ws.Cell(fila, 1).Value = "REPORTE DE CONTROL DE ASISTENCIA Y DESPENSA";
                ws.Range(fila, 1, fila, 10).Merge();
                var cTitulo = ws.Cell(fila, 1);
                cTitulo.Style.Font.Bold = true;
                cTitulo.Style.Font.FontSize = 13;
                cTitulo.Style.Font.FontColor = azulMedio;
                fila++;

                // Fecha y hora
                ws.Cell(fila, 1).Value = $"Generado: {fecha:dd/MM/yyyy  HH:mm:ss}     Sistema: {SistemaVersion}";
                ws.Range(fila, 1, fila, 10).Merge();
                ws.Cell(fila, 1).Style.Font.FontSize = 9;
                ws.Cell(fila, 1).Style.Font.FontColor = grisMedio;
                fila += 2;

                // ── KPI cards en fila horizontal ────────────────────
                void KpiCell(int col, string etiqueta, string valor, XLColor fondo, XLColor colorValor)
                {
                    ws.Cell(fila, col).Value = etiqueta;
                    ws.Cell(fila, col).Style.Font.FontSize = 8;
                    ws.Cell(fila, col).Style.Font.FontColor = grisMedio;
                    ws.Cell(fila, col).Style.Font.Bold = true;
                    ws.Cell(fila, col).Style.Fill.BackgroundColor = fondo;
                    ws.Cell(fila, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    ws.Cell(fila + 1, col).Value = valor;
                    ws.Cell(fila + 1, col).Style.Font.FontSize = 16;
                    ws.Cell(fila + 1, col).Style.Font.Bold = true;
                    ws.Cell(fila + 1, col).Style.Font.FontColor = colorValor;
                    ws.Cell(fila + 1, col).Style.Fill.BackgroundColor = fondo;
                    ws.Cell(fila + 1, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                    ws.Range(fila, col, fila + 1, col + 1).Merge().Style
                        .Border.OutsideBorder = XLBorderStyleValues.Thin;
                    ws.Range(fila, col, fila + 1, col + 1).Style
                        .Border.OutsideBorderColor = grisBorde;
                }
                // Re-hacemos las celdas de KPI sin merge (merge ya no aplica en dos filas independientes)
                void KpiBlock(int col, string etiqueta, string valor, XLColor fondo, XLColor colorValor)
                {
                    var rLabel = ws.Range(fila, col, fila, col + 1);
                    rLabel.Merge();
                    rLabel.FirstCell().Value = etiqueta;
                    rLabel.Style.Font.FontSize = 8;
                    rLabel.Style.Font.Bold = true;
                    rLabel.Style.Font.FontColor = grisMedio;
                    rLabel.Style.Fill.BackgroundColor = fondo;
                    rLabel.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    rLabel.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rLabel.Style.Border.OutsideBorderColor = grisBorde;

                    var rVal = ws.Range(fila + 1, col, fila + 1, col + 1);
                    rVal.Merge();
                    rVal.FirstCell().Value = valor;
                    rVal.Style.Font.FontSize = 18;
                    rVal.Style.Font.Bold = true;
                    rVal.Style.Font.FontColor = colorValor;
                    rVal.Style.Fill.BackgroundColor = fondo;
                    rVal.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    rVal.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    rVal.Style.Border.OutsideBorderColor = grisBorde;
                }

                ws.Row(fila).Height = 18;
                ws.Row(fila + 1).Height = 32;

                KpiBlock(1, "TOTAL EMPLEADOS", Invitados.Count.ToString(), grisClaro, azulMedio);
                KpiBlock(3, "PRESENTES", asistentes.ToString(), verdeBg, verdeOscuro);
                KpiBlock(5, "AUSENTES", (Invitados.Count - asistentes).ToString(), rojoBg, rojoOscuro);
                KpiBlock(7, "% ASISTENCIA", $"{pct:F1}%", azulClaro, azulMedio);
                KpiBlock(9, "REGISTROS FORZADOS", forzados.ToString(), naranjaBg, naranja);

                fila += 4;

                // ── Tabla de encabezados ─────────────────────────────
                var headers = new[]
                {
                    "NÓMINA", "NOMBRE COMPLETO", "DEPARTAMENTO", "SUPERVISOR",
                    "ASISTIÓ", "HORA CHECK-IN", "DERECHO DESPENSA", "ESTADO", "OBSERVACIONES"
                };
                int[] anchos = { 10, 32, 22, 22, 10, 14, 18, 14, 28 };

                for (int col = 0; col < headers.Length; col++)
                {
                    var c = ws.Cell(fila, col + 1);
                    c.Value = headers[col];
                    c.Style.Font.Bold = true;
                    c.Style.Font.FontColor = XLColor.White;
                    c.Style.Font.FontSize = 10;
                    c.Style.Fill.BackgroundColor = azulMedio;
                    c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Distributed;
                    c.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                    c.Style.Border.OutsideBorderColor = azulOscuro;
                    ws.Column(col + 1).Width = anchos[col];
                }
                ws.Row(fila).Height = 22;
                fila++;

                // ── Filas de datos ───────────────────────────────────
                int filaInicio = fila;
                bool alternar = false;

                foreach (var emp in Invitados.OrderBy(e => e.Nomina))
                {
                    var bgFila = alternar ? grisClaro : XLColor.White;

                    // Si no tiene derecho y asistió: fondo ámbar
                    if (emp.RegistroForzado) bgFila = naranjaBg;
                    // Si asistió normalmente: ligero verde
                    else if (emp.Asistio) bgFila = XLColor.FromHtml("#F0FBF0");

                    string[] valores =
                    {
                        emp.Nomina.ToString(),
                        emp.Nombre      ?? "",
                        emp.Departamento ?? "",
                        emp.Supervisor   ?? "",
                        emp.Asistio ? "SÍ" : "NO",
                        emp.HoraCheckIn.HasValue ? emp.HoraCheckIn.Value.ToString("dd/MM/yyyy HH:mm:ss") : "—",
                        emp.TieneDerechoADespensa ? "CON DERECHO" : "SIN DERECHO",
                        emp.RegistroForzado ? "FORZADO" : (emp.Asistio ? "NORMAL" : "AUSENTE"),
                        emp.RegistroForzado ? "Sin derecho — autorizado por operador" : ""
                    };

                    XLColor[] coloresTxt =
                    {
                        azulOscuro,
                        azulOscuro,
                        grisMedio,
                        grisMedio,
                        emp.Asistio ? verdeOscuro : rojoOscuro,
                        emp.Asistio ? verdeOscuro : grisMedio,
                        emp.TieneDerechoADespensa ? verdeOscuro : rojoOscuro,
                        emp.RegistroForzado ? naranja : (emp.Asistio ? verdeOscuro : grisMedio),
                        naranja
                    };

                    for (int col = 0; col < valores.Length; col++)
                    {
                        var c = ws.Cell(fila, col + 1);
                        c.Value = valores[col];
                        c.Style.Font.FontColor = coloresTxt[col];
                        c.Style.Font.FontSize = 10;
                        c.Style.Fill.BackgroundColor = bgFila;
                        c.Style.Alignment.Horizontal = col == 0 || col == 4 || col == 5 || col == 7
                            ? XLAlignmentHorizontalValues.Center
                            : XLAlignmentHorizontalValues.Left;
                        c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Distributed;
                        c.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                        c.Style.Border.OutsideBorderColor = grisBorde;

                        if (col == 4 && emp.Asistio) c.Style.Font.Bold = true;
                        if (col == 6 && !emp.TieneDerechoADespensa) c.Style.Font.Bold = true;
                    }
                    ws.Row(fila).Height = 18;
                    fila++;
                    alternar = !alternar;
                }

                // Borde exterior de la tabla completa
                ws.Range(filaInicio - 1, 1, fila - 1, headers.Length)
                    .Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                ws.Range(filaInicio - 1, 1, fila - 1, headers.Length)
                    .Style.Border.OutsideBorderColor = azulMedio;

                fila += 2;

                // ── Nota al pie ─────────────────────────────────────
                ws.Cell(fila, 1).Value =
                    $"Reporte generado automáticamente por {SistemaVersion} el {fecha:dd/MM/yyyy} a las {fecha:HH:mm:ss}. " +
                    "Los registros marcados como FORZADO fueron autorizados manualmente por el operador de turno.";
                ws.Range(fila, 1, fila, 9).Merge();
                ws.Cell(fila, 1).Style.Font.FontSize = 8;
                ws.Cell(fila, 1).Style.Font.Italic = true;
                ws.Cell(fila, 1).Style.Font.FontColor = grisMedio;
                ws.Cell(fila, 1).Style.Alignment.WrapText = true;
                ws.Row(fila).Height = 26;

                // Freeze encabezados
                ws.SheetView.FreezeRows(filaInicio);

                // AutoFilter en encabezados
                ws.Range(filaInicio - 1, 1, fila - 3, headers.Length).SetAutoFilter();

                // ════════════════════════════════════════════════════
                //  HOJA 2: RESUMEN EJECUTIVO
                // ════════════════════════════════════════════════════
                var wsRes = wb.Worksheets.Add("Resumen Ejecutivo");
                wsRes.ShowGridLines = false;
                wsRes.Column(1).Width = 36;
                wsRes.Column(2).Width = 18;

                int r2 = 1;

                void SeccionResumen(string titulo)
                {
                    r2++;
                    wsRes.Cell(r2, 1).Value = titulo;
                    wsRes.Range(r2, 1, r2, 2).Merge();
                    wsRes.Cell(r2, 1).Style.Font.Bold = true;
                    wsRes.Cell(r2, 1).Style.Font.FontSize = 11;
                    wsRes.Cell(r2, 1).Style.Font.FontColor = XLColor.White;
                    wsRes.Cell(r2, 1).Style.Fill.BackgroundColor = azulMedio;
                    wsRes.Cell(r2, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                    wsRes.Row(r2).Height = 20;
                    r2++;
                }

                void FilaResumen(string concepto, string valor, bool negrita = false,
                    XLColor? colorVal = null)
                {
                    wsRes.Cell(r2, 1).Value = concepto;
                    wsRes.Cell(r2, 2).Value = valor;
                    wsRes.Cell(r2, 1).Style.Font.FontSize = 10;
                    wsRes.Cell(r2, 2).Style.Font.FontSize = 10;
                    wsRes.Cell(r2, 2).Style.Font.Bold = negrita;
                    wsRes.Cell(r2, 1).Style.Font.FontColor = XLColor.FromHtml("#334155");
                    wsRes.Cell(r2, 2).Style.Font.FontColor = colorVal ?? azulOscuro;
                    wsRes.Cell(r2, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
                    wsRes.Range(r2, 1, r2, 2).Style.Border.BottomBorder = XLBorderStyleValues.Dotted;
                    wsRes.Range(r2, 1, r2, 2).Style.Border.BottomBorderColor = grisBorde;
                    wsRes.Row(r2).Height = 17;
                    r2++;
                }

                // Cabecera hoja resumen
                wsRes.Cell(r2, 1).Value = NombreEmpresa;
                wsRes.Range(r2, 1, r2, 2).Merge();
                wsRes.Cell(r2, 1).Style.Font.Bold = true;
                wsRes.Cell(r2, 1).Style.Font.FontSize = 13;
                wsRes.Cell(r2, 1).Style.Font.FontColor = azulOscuro;
                r2++;
                wsRes.Cell(r2, 1).Value = $"Resumen Ejecutivo — {fecha:MMMM yyyy}";
                wsRes.Range(r2, 1, r2, 2).Merge();
                wsRes.Cell(r2, 1).Style.Font.FontSize = 10;
                wsRes.Cell(r2, 1).Style.Font.FontColor = grisMedio;
                r2 += 2;

                SeccionResumen("COBERTURA GENERAL");
                FilaResumen("Total de empleados registrados", Invitados.Count.ToString("N0"));
                FilaResumen("Empleados con derecho a despensa", conDer.ToString("N0"), false, verdeOscuro);
                FilaResumen("Empleados sin derecho a despensa", sinDer.ToString("N0"), false, rojoOscuro);

                SeccionResumen("ASISTENCIA DEL DÍA");
                FilaResumen("Total de asistentes", asistentes.ToString("N0"), true, verdeOscuro);
                FilaResumen("Ausentes", (Invitados.Count - asistentes).ToString("N0"), true, rojoOscuro);
                FilaResumen("Porcentaje de asistencia", $"{pct:F2}%", true, pct >= 80 ? verdeOscuro : naranja);
                FilaResumen("Registros forzados (sin derecho)", forzados.ToString("N0"), false, forzados > 0 ? naranja : verdeOscuro);

                SeccionResumen("ASISTENTES CON DERECHO A DESPENSA");
                var asistConDer = Invitados.Count(x => x.Asistio && x.TieneDerechoADespensa);
                var asistSinDer = Invitados.Count(x => x.Asistio && !x.TieneDerechoADespensa);
                FilaResumen("Asistentes CON derecho", asistConDer.ToString("N0"), false, verdeOscuro);
                FilaResumen("Asistentes SIN derecho (forzado)", asistSinDer.ToString("N0"), false, naranja);

                SeccionResumen("REGISTRO");
                FilaResumen("Fecha de corte", fecha.ToString("dd/MM/yyyy"));
                FilaResumen("Hora de generación", fecha.ToString("HH:mm:ss"));
                FilaResumen("Sistema", SistemaVersion);

                // Nota ejecutiva
                r2 += 2;
                wsRes.Cell(r2, 1).Value =
                    "Este documento es confidencial y de uso exclusivo del Departamento de Recursos Humanos. " +
                    "Los registros forzados requieren verificación y autorización del responsable de área.";
                wsRes.Range(r2, 1, r2, 2).Merge();
                wsRes.Cell(r2, 1).Style.Font.FontSize = 8;
                wsRes.Cell(r2, 1).Style.Font.Italic = true;
                wsRes.Cell(r2, 1).Style.Font.FontColor = grisMedio;
                wsRes.Cell(r2, 1).Style.Alignment.WrapText = true;
                wsRes.Row(r2).Height = 32;

                // ════════════════════════════════════════════════════
                //  HOJA 3: PERSONAL SIN DERECHO QUE ASISTIÓ
                // ════════════════════════════════════════════════════
                var forzadosLista = Invitados.Where(x => x.RegistroForzado).OrderBy(x => x.Nombre).ToList();
                if (forzadosLista.Any())
                {
                    var wsForzados = wb.Worksheets.Add("Alertas — Forzados");
                    wsForzados.ShowGridLines = false;
                    wsForzados.Column(1).Width = 12;
                    wsForzados.Column(2).Width = 32;
                    wsForzados.Column(3).Width = 24;
                    wsForzados.Column(4).Width = 24;
                    wsForzados.Column(5).Width = 14;

                    int rf = 1;
                    wsForzados.Cell(rf, 1).Value = "⚠ REGISTROS FORZADOS — Personal SIN DERECHO que asistió";
                    wsForzados.Range(rf, 1, rf, 5).Merge();
                    wsForzados.Cell(rf, 1).Style.Font.Bold = true;
                    wsForzados.Cell(rf, 1).Style.Font.FontSize = 12;
                    wsForzados.Cell(rf, 1).Style.Font.FontColor = rojoOscuro;
                    wsForzados.Row(rf).Height = 24;
                    rf += 2;

                    string[] hForzados = { "NÓMINA", "NOMBRE", "DEPARTAMENTO", "SUPERVISOR", "HORA" };
                    int[] aForzados = { 12, 32, 24, 24, 14 };
                    for (int col = 0; col < hForzados.Length; col++)
                    {
                        var c = wsForzados.Cell(rf, col + 1);
                        c.Value = hForzados[col];
                        c.Style.Font.Bold = true;
                        c.Style.Font.FontColor = XLColor.White;
                        c.Style.Fill.BackgroundColor = rojoOscuro;
                        c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        wsForzados.Column(col + 1).Width = aForzados[col];
                    }
                    wsForzados.Row(rf).Height = 20;
                    rf++;

                    foreach (var emp in forzadosLista)
                    {
                        string[] vf = {
                            emp.Nomina.ToString(),
                            emp.Nombre ?? "",
                            emp.Departamento ?? "",
                            emp.Supervisor ?? "",
                            emp.HoraCheckIn?.ToString("HH:mm:ss") ?? "—"
                        };
                        for (int col = 0; col < vf.Length; col++)
                        {
                            var c = wsForzados.Cell(rf, col + 1);
                            c.Value = vf[col];
                            c.Style.Fill.BackgroundColor = naranjaBg;
                            c.Style.Font.FontSize = 10;
                            c.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                            c.Style.Border.OutsideBorderColor = grisBorde;
                        }
                        wsForzados.Row(rf).Height = 17;
                        rf++;
                    }
                }

                // Guardar
                var fileName = $"Asistencia_RH_{fecha:yyyyMMdd_HHmm}.xlsx";
                var filePath = Path.Combine(FileSystem.CacheDirectory, fileName);
                wb.SaveAs(filePath);
                return filePath;
            });
        }

        // ════════════════════════════════════════════════════════════════
        //  REPORTE TXT — Imprimible, estilo HR profesional
        // ════════════════════════════════════════════════════════════════
        private async Task<string> GenerarTXT()
        {
            var sb = new StringBuilder();
            var fecha = DateTime.Now;
            int total = Invitados.Count;
            int asistentes = Invitados.Count(x => x.Asistio);
            int ausentes = total - asistentes;
            int conDer = Invitados.Count(x => x.TieneDerechoADespensa);
            int sinDer = total - conDer;
            int forzados = Invitados.Count(x => x.RegistroForzado);
            double pct = total > 0 ? (double)asistentes / total * 100 : 0;

            const string SEP = "═══════════════════════════════════════════════════════════════════════════";
            const string SEP2 = "───────────────────────────────────────────────────────────────────────────";

            // ── Encabezado ──────────────────────────────────────────
            sb.AppendLine(SEP);
            sb.AppendLine($"  {NombreEmpresa}");
            sb.AppendLine($"  {DepartamentoRH}");
            sb.AppendLine(SEP);
            sb.AppendLine($"  REPORTE DE CONTROL DE ASISTENCIA Y DESPENSA");
            sb.AppendLine($"  Fecha : {fecha:dddd, dd 'de' MMMM 'de' yyyy}");
            sb.AppendLine($"  Hora  : {fecha:HH:mm:ss}   |   Sistema: {SistemaVersion}");
            sb.AppendLine(SEP);
            sb.AppendLine();

            // ── Resumen ejecutivo ───────────────────────────────────
            sb.AppendLine("  RESUMEN EJECUTIVO");
            sb.AppendLine(SEP2);
            sb.AppendLine($"  {"Total de empleados en nómina:",-38} {total,5}");
            sb.AppendLine($"  {"Empleados CON derecho a despensa:",-38} {conDer,5}");
            sb.AppendLine($"  {"Empleados SIN derecho a despensa:",-38} {sinDer,5}");
            sb.AppendLine(SEP2);
            sb.AppendLine($"  {"Total de asistentes el día de hoy:",-38} {asistentes,5}");
            sb.AppendLine($"  {"Total de ausentes:",-38} {ausentes,5}");
            sb.AppendLine($"  {"Porcentaje de asistencia:",-38} {pct,4:F1}%");
            sb.AppendLine($"  {"Registros forzados (sin derecho):",-38} {forzados,5}");
            sb.AppendLine(SEP2);
            sb.AppendLine($"  {"Asistentes CON derecho a despensa:",-38} {Invitados.Count(x => x.Asistio && x.TieneDerechoADespensa),5}");
            sb.AppendLine($"  {"Asistentes SIN derecho (forzados):",-38} {Invitados.Count(x => x.Asistio && !x.TieneDerechoADespensa),5}");
            sb.AppendLine(SEP);
            sb.AppendLine();

            // ── Tabla de detalle ────────────────────────────────────
            sb.AppendLine("  DETALLE DE ASISTENCIA");
            sb.AppendLine(SEP2);
            sb.AppendLine($"  {"NÓM",-6} {"NOMBRE",-28} {"DEPARTAMENTO",-20} {"ASIST",-6} {"HORA",-9} {"DESPENSA",-12} {"OBS",-25}");
            sb.AppendLine($"  {"───",-6} {"──────────────────────────",-28} {"──────────────────",-20} {"─────",-6} {"───────",-9} {"──────────",-12} {"─────────────────────────",-25}");

            foreach (var emp in Invitados.OrderBy(e => e.Nomina))
            {
                var nombre = Truncar(emp.Nombre, 27);
                var depto = Truncar(emp.Departamento, 19);
                var asistio = emp.Asistio ? "SI" : "NO";
                var hora = emp.HoraCheckIn?.ToString("HH:mm") ?? "——";
                var desp = emp.TieneDerechoADespensa ? "CON DER." : "SIN DER.";
                var obs = emp.RegistroForzado ? "⚠ FORZADO/SIN DERECHO" : "";

                sb.AppendLine($"  {emp.Nomina,-6} {nombre,-28} {depto,-20} {asistio,-6} {hora,-9} {desp,-12} {obs,-25}");
            }
            sb.AppendLine(SEP);
            sb.AppendLine();

            // ── Sección de alertas ──────────────────────────────────
            var forzadosLista = Invitados.Where(x => x.RegistroForzado).ToList();
            if (forzadosLista.Any())
            {
                sb.AppendLine("  ⚠  ALERTAS — REGISTROS FORZADOS (REQUIEREN VERIFICACIÓN)");
                sb.AppendLine(SEP2);
                sb.AppendLine($"  Los siguientes empleados NO tienen derecho a despensa pero fueron registrados:");
                sb.AppendLine();
                foreach (var emp in forzadosLista.OrderBy(e => e.Nombre))
                    sb.AppendLine($"  • [{emp.Nomina}] {emp.Nombre} — {emp.Departamento}" +
                                  $"   Hora: {emp.HoraCheckIn:HH:mm:ss}");
                sb.AppendLine(SEP);
                sb.AppendLine();
            }

            // ── Pie de página ───────────────────────────────────────
            sb.AppendLine($"  Documento generado automáticamente por {SistemaVersion}.");
            sb.AppendLine($"  Uso exclusivo del {DepartamentoRH}.");
            sb.AppendLine($"  CONFIDENCIAL — No distribuir sin autorización.");
            sb.AppendLine(SEP);

            var fileName = $"Asistencia_RH_{fecha:yyyyMMdd_HHmm}.txt";
            var filePath = Path.Combine(FileSystem.CacheDirectory, fileName);
            await File.WriteAllTextAsync(filePath, sb.ToString(), Encoding.UTF8);
            return filePath;
        }

        // ════════════════════════════════════════════════════════════════
        //  REPORTE CSV — Limpio, con hoja de resumen al final
        // ════════════════════════════════════════════════════════════════
        private async Task<string> GenerarCSV()
        {
            var sb = new StringBuilder();
            var fecha = DateTime.Now;
            int total = Invitados.Count;
            int asistentes = Invitados.Count(x => x.Asistio);
            double pct = total > 0 ? (double)asistentes / total * 100 : 0;

            // Meta-información
            sb.AppendLine($"# {NombreEmpresa}");
            sb.AppendLine($"# {DepartamentoRH}");
            sb.AppendLine($"# Reporte de Asistencia — {fecha:dd/MM/yyyy HH:mm:ss}");
            sb.AppendLine($"# Sistema: {SistemaVersion}");
            sb.AppendLine();

            // Encabezados de datos
            sb.AppendLine("NOMINA,NOMBRE,DEPARTAMENTO,SUPERVISOR,ASISTIO,HORA_CHECKIN,DERECHO_DESPENSA,TIPO_REGISTRO,OBSERVACIONES");

            foreach (var emp in Invitados.OrderBy(e => e.Nomina))
            {
                var obs = emp.RegistroForzado ? "FORZADO — Sin derecho, autorizado por operador" : "";
                var tipo = emp.RegistroForzado ? "FORZADO" : (emp.Asistio ? "NORMAL" : "AUSENTE");

                sb.AppendLine(string.Join(",",
                    emp.Nomina,
                    Q(emp.Nombre),
                    Q(emp.Departamento),
                    Q(emp.Supervisor),
                    emp.Asistio ? "SI" : "NO",
                    emp.HoraCheckIn.HasValue ? emp.HoraCheckIn.Value.ToString("HH:mm:ss") : "",
                    emp.TieneDerechoADespensa ? "CON DERECHO" : "SIN DERECHO",
                    tipo,
                    Q(obs)
                ));
            }

            // Bloque de resumen al pie
            sb.AppendLine();
            sb.AppendLine("# ──────────────── RESUMEN ────────────────");
            sb.AppendLine($"CONCEPTO,VALOR");
            sb.AppendLine($"Total empleados,{total}");
            sb.AppendLine($"Con derecho a despensa,{Invitados.Count(x => x.TieneDerechoADespensa)}");
            sb.AppendLine($"Sin derecho a despensa,{Invitados.Count(x => !x.TieneDerechoADespensa)}");
            sb.AppendLine($"Total asistentes,{asistentes}");
            sb.AppendLine($"Ausentes,{total - asistentes}");
            sb.AppendLine($"Porcentaje asistencia,{pct:F2}%");
            sb.AppendLine($"Asistentes con derecho,{Invitados.Count(x => x.Asistio && x.TieneDerechoADespensa)}");
            sb.AppendLine($"Asistentes sin derecho (forzados),{Invitados.Count(x => x.Asistio && !x.TieneDerechoADespensa)}");
            sb.AppendLine($"Fecha generación,{fecha:dd/MM/yyyy}");
            sb.AppendLine($"Hora generación,{fecha:HH:mm:ss}");

            var fileName = $"Asistencia_RH_{fecha:yyyyMMdd_HHmm}.csv";
            var filePath = Path.Combine(FileSystem.CacheDirectory, fileName);
            await File.WriteAllTextAsync(filePath, sb.ToString(), Encoding.UTF8);
            return filePath;
        }

        // ════════════════════════════════════════════════════════════════
        //  REPORTE JSON — Estructura limpia para analítica HR
        // ════════════════════════════════════════════════════════════════
        private async Task<string> GenerarJSON()
        {
            var fecha = DateTime.Now;
            int total = Invitados.Count;
            int asist = Invitados.Count(x => x.Asistio);

            var reporte = new
            {
                metadata = new
                {
                    empresa = NombreEmpresa,
                    departamento = DepartamentoRH,
                    sistema = SistemaVersion,
                    fechaCorte = fecha.ToString("yyyy-MM-dd"),
                    horaCorte = fecha.ToString("HH:mm:ss"),
                    generadoEn = fecha.ToString("o")
                },
                resumen = new
                {
                    totalEmpleados = total,
                    conDerechoDespensa = Invitados.Count(x => x.TieneDerechoADespensa),
                    sinDerechoDespensa = Invitados.Count(x => !x.TieneDerechoADespensa),
                    totalAsistentes = asist,
                    totalAusentes = total - asist,
                    porcentajeAsistencia = Math.Round(total > 0 ? (double)asist / total * 100 : 0, 3),
                    asistentesConDerecho = Invitados.Count(x => x.Asistio && x.TieneDerechoADespensa),
                    asistentesSinDerecho = Invitados.Count(x => x.Asistio && !x.TieneDerechoADespensa),
                    registrosForzados = Invitados.Count(x => x.RegistroForzado)
                },
                empleados = Invitados
                    .OrderBy(e => e.Nomina)
                    .Select(e => new
                    {
                        nomina = e.Nomina,
                        nombre = e.Nombre,
                        departamento = e.Departamento,
                        supervisor = e.Supervisor,
                        asistio = e.Asistio,
                        horaCheckIn = e.HoraCheckIn?.ToString("HH:mm:ss"),
                        tieneDerechoADespensa = e.TieneDerechoADespensa,
                        tipoRegistro = e.RegistroForzado ? "FORZADO" : (e.Asistio ? "NORMAL" : "AUSENTE"),
                        observaciones = e.RegistroForzado
                            ? "Sin derecho a despensa — registrado por autorización del operador" : null
                    }),
                alertas = Invitados
                    .Where(x => x.RegistroForzado)
                    .OrderBy(x => x.Nombre)
                    .Select(e => new
                    {
                        nomina = e.Nomina,
                        nombre = e.Nombre,
                        departamento = e.Departamento,
                        hora = e.HoraCheckIn?.ToString("HH:mm:ss"),
                        motivo = "Asistencia registrada sin derecho a despensa — requiere verificación"
                    })
            };

            var json = JsonConvert.SerializeObject(reporte, Formatting.Indented);
            var fileName = $"Asistencia_RH_{fecha:yyyyMMdd_HHmm}.json";
            var filePath = Path.Combine(FileSystem.CacheDirectory, fileName);
            await File.WriteAllTextAsync(filePath, json, Encoding.UTF8);
            return filePath;
        }

        // ════════════════════════════════════════════════════════════════
        //  UTILIDADES
        // ════════════════════════════════════════════════════════════════
        /// <summary>Envuelve un valor en comillas CSV, escapando comillas internas.</summary>
        private static string Q(string v)
            => v == null ? "" : $"\"{v.Replace("\"", "\"\"")}\"";

        /// <summary>Trunca un texto a una longitud máxima añadiendo "…" si es necesario.</summary>
        private static string Truncar(string texto, int max)
        {
            if (string.IsNullOrEmpty(texto)) return "";
            return texto.Length <= max ? texto : texto[..(max - 1)] + "…";
        }

        private async Task CompartirArchivo(string filePath)
        {
            await Share.Default.RequestAsync(new ShareFileRequest
            {
                Title = "Reporte de Asistencia — RH",
                File = new ShareFile(filePath)
            });
        }

        /// <summary>Convierte registros del formato antiguo JSON (con Data anidado).</summary>
        private List<QrResult> ConvertirFormatoAntiguo(List<QrResult> datosAntiguos)
        {
            foreach (var item in datosAntiguos.Where(i => i.Data != null))
            {
                item.Nomina = item.Data.ID;
                item.Nombre = item.Data.Nombre;
                item.Departamento = item.Data.Unidad;
            }
            return datosAntiguos;
        }

        [RelayCommand]
        private async Task CargarJson()
        {
            try
            {
                IsLoading = true;
                StatusMessage = "Cargando archivo JSON...";
                var resultado = await FilePicker.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona el archivo JSON",
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                    {
                        { DevicePlatform.WinUI,   new[] { ".json" } },
                        { DevicePlatform.macOS,   new[] { ".json" } },
                        { DevicePlatform.Android, new[] { "application/json" } },
                        { DevicePlatform.iOS,     new[] { "public.json" } }
                    })
                });
                if (resultado != null)
                {
                    using var stream = await resultado.OpenReadAsync();
                    using var reader = new StreamReader(stream);
                    var json = await reader.ReadToEndAsync();
                    await File.WriteAllTextAsync(_dataFilePath, json);
                    var data = JsonConvert.DeserializeObject<List<QrResult>>(json);
                    await CargarAsistencia(data);
                    Invitados.Clear();
                    foreach (var item in data.OrderBy(i => i.Data?.Nombre))
                        Invitados.Add(item);
                    StatusMessage = $"✅ {Invitados.Count} registros cargados";
                    FiltrarInvitados();
                }
            }
            catch (Exception ex) { StatusMessage = $"❌ Error: {ex.Message}"; }
            finally { IsLoading = false; }
        }

        public ICommand MostrarDetallesCommand => new Command(() =>
        {
            MostrarDetalles = true;
        });

        public ICommand CerrarDetallesCommand => new Command(() =>
        {
            MostrarDetalles = false;
        });
    }
}
