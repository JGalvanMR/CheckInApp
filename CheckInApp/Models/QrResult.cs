using System;
using Newtonsoft.Json;

namespace CheckInApp.Models
{
    public class QrResult
    {
        public string FileName { get; set; }
        public string DecodedData { get; set; }
        public string Timestamp { get; set; }

        [JsonIgnore]
        public InvitadoData Data => !string.IsNullOrEmpty(DecodedData)
            ? JsonConvert.DeserializeObject<InvitadoData>(DecodedData)
            : null;

        [JsonIgnore]
        public bool Asistio { get; set; }

        [JsonIgnore]
        public DateTime? HoraCheckIn { get; set; }

        // Propiedades de datos del Excel
        public int Nomina { get; set; }
        public string Codigo { get; set; }
        public string CodigoBarras { get; set; }
        public string Nombre { get; set; }
        public string Supervisor { get; set; }
        public string Departamento { get; set; }
        public bool TieneDerechoADespensa { get; set; }
        public bool ExamenMedico { get; set; }
        public bool RetencionPendiente { get; set; }

        // Propiedades específicas para Útiles Escolares
        public bool AplicaPrimaria { get; set; }
        public bool AplicaPreescolar { get; set; }
        public bool TieneDerechoAUtiles { get; set; }
        public bool RegistroForzado { get; set; }

        // Padrón de rifa (una sola lista, sin niveles escolares)
        public bool EsRifa { get; set; }

        // Entrega de artículos (ej. "COBIJA"): si tiene valor, el registro es una entrega, no rifa ni útiles.
        public string Entrega { get; set; }

        [JsonIgnore]
        public bool EsDespensa => Entrega == "DESPENSA";

        [JsonIgnore]
        public string AvisoForzado => !EsDespensa
            ? "⚠️ Este empleado NO tiene derecho a útiles escolares. Registro autorizado manualmente."
            : TieneDerechoADespensa
                ? "⚠️ Examen médico pendiente. Entrega autorizada manualmente."
                : "⚠️ Este empleado NO tiene derecho a despensa. Entrega autorizada manualmente.";

        // En la hoja PARTICIPANTES: recibe boleto. Si es false, solo se registra su asistencia a la Posada.
        public bool EsParticipante { get; set; }

        // Número de boleto consecutivo, asignado al confirmar asistencia (0 = sin boleto)
        public int Boleto { get; set; }

        // Propiedades nuevas en QrResult.cs
        public int CantidadPaquetes { get; set; } = 1; // Por defecto 1 si no se especifica
        public string NivelEscolarTexto { get; set; } // Ej: "2 PRIMARIA" o "PREESCOLAR"

        [JsonIgnore]
        public string EstadoDerecho
        {
            get
            {
                if (EsDespensa) return TieneDerechoADespensa ? "🛒 ENTREGA: DESPENSA" : "⚠️ SIN DERECHO A DESPENSA";
                if (!string.IsNullOrEmpty(Entrega)) return "🧣 ENTREGA: " + Entrega;
                if (EsRifa) return EsParticipante ? "🎟️ PARTICIPA EN LA RIFA" : "🎉 ASISTE · NO PARTICIPA EN RIFA";
                if (AplicaPrimaria && AplicaPreescolar) return "🎒 PRIMARIA Y PREESCOLAR";
                if (AplicaPrimaria) return "📚 PRIMARIA";
                if (AplicaPreescolar) return "🖍️ PREESCOLAR";
                return "⚠️ SIN DERECHO";
            }
        }
    }

    public class InvitadoData
    {
        [JsonProperty("Evento")]
        public string Evento { get; set; }

        [JsonProperty("ID")]
        public int ID { get; set; }

        [JsonProperty("Nombre")]
        public string Nombre { get; set; }

        [JsonProperty("Unidad")]
        public string Unidad { get; set; }

        [JsonProperty("Fecha")]
        public string Fecha { get; set; }

        [JsonProperty("Hash")]
        public string Hash { get; set; }
    }
}