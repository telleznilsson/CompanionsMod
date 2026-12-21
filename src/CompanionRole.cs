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
        ToggleMount = 9     // Montar como pasajero / desmontar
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
    }


    /// <summary>Servidor -> clientes cercanos: vocalización del acompañante.</summary>
    [ProtoContract]
    public class CompanionTalkPacket
    {
        [ProtoMember(1)] public long EntityId;
        [ProtoMember(2)] public int TalkType;
    }
}
