using ProtoBuf;

namespace CompanionsMod
{
    public enum CompanionRole
    {
        None = 0,
        Harvester = 1,   // Cosechador
        Lumberjack = 2,  // Leñador
        Guardian = 3     // Guardián
    }

    internal static class CompanionRoleRules
    {
        // The same close-work defense motor is available to both productive roles.
        // Keep the persisted RecollectionCloseDefense key/packet field for save and
        // network compatibility; this helper defines which roles may use that flag.
        public static bool SupportsCloseWorkDefense(CompanionRole role)
        {
            return role == CompanionRole.Harvester || role == CompanionRole.Lumberjack;
        }
    }

    public enum CompanionAction
    {
        Hire = 0,           // Pagar servicios (o renovar)
        SetRole = 1,        // Asignar función (compatibilidad)
        AssignStorage = 2,  // Siguiente clic derecho en un cofre = almacenamiento
        AssignBed = 3,      // Siguiente clic derecho en una cama = cama
        OpenGear = 4,       // Abrir la ventana con el inventario del acompañante
        SetOrder = 5,       // Role = CompanionOrder (continuar / pausar / seguirme)
        SetHome = 7,        // Hogar = donde estás ahora
        SetWorkConfig = 8,  // Rol + modo opcional + radio de trabajo
        ToggleMount = 9,    // Montar como pasajero / desmontar
        OpenDress = 10      // Abrir ropa y accesorios cosméticos del acompañante
    }

    public enum CompanionGuardianMode
    {
        Guard = 0,
        Escort = 1
    }

    public enum CompanionOrder
    {
        Work = 0,    // Continuar: trabaja según su función
        Pause = 1,   // Pausar: se queda quieto (por defecto al contratar)
        Follow = 2   // Seguirme
    }

    [ProtoContract]
    public class CompanionActionPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public int Action;
        [ProtoMember(3)] public int Role;
        [ProtoMember(4)] public int Option;
        [ProtoMember(5)] public int Radius;
        [ProtoMember(6)] public bool RecollectionCloseDefense;
    }

    /// <summary>Servidor -> cliente: contenido del inventario del acompañante.</summary>
    [ProtoContract]
    public class CompanionGearPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public byte[] Data;
        // El servidor cierra el inventario cuando el NPC muere, desaparece o pierde el contrato.
        [ProtoMember(3)] public bool Close;
    }


    /// <summary>Servidor -> clientes cercanos: vocalización del acompañante.</summary>
    [ProtoContract]
    public class CompanionTalkPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public int TalkType;
    }

    /// <summary>Cliente -> servidor: fija una sola vez el nombre y aspecto del acompañante contratado.</summary>
    [ProtoContract]
    public class CompanionAppearancePacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public string Name;
        [ProtoMember(3)] public string[] PartCodes;
        [ProtoMember(4)] public string[] VariantCodes;
    }

    /// <summary>Servidor -> cliente: confirma o rechaza la fijación cosmética.</summary>
    [ProtoContract]
    public class CompanionAppearanceResultPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public bool Accepted;
    }

    /// <summary>Servidor -> cliente: abre la personalización inicial tras contratar por primera vez.</summary>
    [ProtoContract]
    public class CompanionAppearancePromptPacket
    {
        [ProtoMember(1)] public long EntityId;
    }

    /// <summary>Servidor -> cliente: abre o cierra el inventario de ropa y accesorios del NPC.</summary>
    [ProtoContract]
    public class CompanionDressPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public bool Close;
    }
}
