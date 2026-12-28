namespace OrderLink.Core.Shopify;

/// <summary>The GraphQL sent to Shopify. No customer details are asked for, because the link doesn't need them.</summary>
public static class ShopQueries
{
    public const string Orders = """
        query Orders($filter: String!, $after: String) {
          orders(first: 50, after: $after, query: $filter, sortKey: UPDATED_AT) {
            pageInfo { hasNextPage endCursor }
            nodes {
              legacyResourceId name currencyCode test displayFinancialStatus
              totalPriceSet { shopMoney { amount } }
              totalRefundedSet { shopMoney { amount } }
            }
          }
        }
        """;

    public const string OrderExists = "query OrderExists($id: ID!) { order(id: $id) { legacyResourceId } }";

    public const string Order = """
        query Order($id: ID!, $after: String) {
          order(id: $id) {
            name processedAt currencyCode test taxesIncluded
            totalPriceSet { shopMoney { amount } }
            lineItems(first: 50, after: $after) {
              pageInfo { hasNextPage endCursor }
              nodes {
                name sku quantity isGiftCard
                originalUnitPriceSet { shopMoney { amount } }
                discountAllocations { allocatedAmountSet { shopMoney { amount } } }
                taxLines { priceSet { shopMoney { amount } } }
              }
            }
            shippingLines(first: 10) {
              pageInfo { hasNextPage }
              nodes {
                title
                originalPriceSet { shopMoney { amount } }
                discountAllocations { allocatedAmountSet { shopMoney { amount } } }
                taxLines { priceSet { shopMoney { amount } } }
              }
            }
          }
        }
        """;

    public const string RefundIds = "query RefundIds($id: ID!) { order(id: $id) { refunds(first: 100) { legacyResourceId } } }";

    public const string Refund = """
        query Refund($id: ID!) {
          refund(id: $id) {
            processedAt
            order { legacyResourceId currencyCode test }
            refundLineItems(first: 100) {
              pageInfo { hasNextPage }
              nodes {
                quantity
                subtotalSet { shopMoney { amount } }
                totalTaxSet { shopMoney { amount } }
                lineItem { name sku isGiftCard }
              }
            }
            refundShippingLines(first: 10) {
              pageInfo { hasNextPage }
              nodes { subtotalAmountSet { shopMoney { amount } } taxAmountSet { shopMoney { amount } } }
            }
            orderAdjustments(first: 10) {
              pageInfo { hasNextPage }
              nodes { amountSet { shopMoney { amount } } taxAmountSet { shopMoney { amount } } }
            }
            transactions(first: 20) {
              pageInfo { hasNextPage }
              nodes { kind status amountSet { shopMoney { amount } } }
            }
          }
        }
        """;
}
