namespace OrderSaga.Orders.Ordering;

public sealed class OrderOptions
{
    public const string Section = "Orders";

    /// <summary>
    /// Quanto tempo um pedido pode levar até ser cancelado. O padrão dá folga para o Wolverine retomar as mensagens
    /// de um processo que caiu, o que leva pouco mais de um minuto.
    /// </summary>
    public TimeSpan Deadline { get; set; } = TimeSpan.FromMinutes(5);

    public bool IsValid() => Deadline >= TimeSpan.FromSeconds(1) && Deadline <= TimeSpan.FromDays(1);
}
