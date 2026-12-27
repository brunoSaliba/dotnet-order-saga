using System.Text.RegularExpressions;
using OrderSaga.Contracts;

namespace OrderSaga.Orders.Api;

/// <summary>Confere o que veio do cliente antes de qualquer acesso ao banco.</summary>
internal static partial class PlaceOrderValidation
{
    public const string KeyHeader = "Idempotency-Key";

    /// <summary>Os erros por campo, vazio quando o pedido é válido. As mensagens não repetem o valor recebido.</summary>
    public static Dictionary<string, string[]> Validate(string? key, PlaceOrderRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (key is null || !KeyFormat().IsMatch(key))
        {
            errors[KeyHeader] = ["Envie uma vez, com 1 a 64 letras, números, '-' ou '_'."];
        }

        if (request.Items is not { Count: >= 1 and <= OrderLimits.MaxItems })
        {
            errors["items"] = [$"Envie de 1 a {OrderLimits.MaxItems} itens."];
            return errors;
        }

        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (item is null)
            {
                errors[$"items[{index}]"] = ["O item não pode ser nulo."];
                continue;
            }

            if (item.Sku is null || !SkuFormat().IsMatch(item.Sku))
            {
                errors[$"items[{index}].sku"] = ["Use de 1 a 32 letras maiúsculas, números ou '-'."];
            }

            if (item.Quantity is < 1 or > OrderLimits.MaxQuantity)
            {
                errors[$"items[{index}].quantity"] = [$"Use de 1 a {OrderLimits.MaxQuantity}."];
            }
        }

        if (request.Items.Where(item => item is not null).GroupBy(item => item.Sku).Any(group => group.Count() > 1))
        {
            errors["items"] = ["Cada SKU pode aparecer uma única vez."];
        }

        return errors;
    }

    // \z e não $: o $ aceitaria uma quebra de linha no fim.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex KeyFormat();

    [GeneratedRegex(@"\A[A-Z0-9-]{1,32}\z")]
    private static partial Regex SkuFormat();
}
