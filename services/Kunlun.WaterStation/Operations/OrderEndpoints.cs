using System.Security.Claims;
using System.Text.Json;
using Kunlun.WaterStation.Auth;
using Npgsql;

namespace Kunlun.WaterStation.Operations;

public static class OrderEndpoints
{
    private const string MemberReadOnly = "会员端只能查看记录，订水、取消请联系门店办理";

    public static void MapOrderEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/orders/{orderId:guid}/accept", async (Guid orderId, ClaimsPrincipal user, NpgsqlDataSource db, KunlunOrderRepository repo, CancellationToken ct) =>
        {
            if (!user.HasClaim("perm", KunlunPermissions.OrderAccept)) return Results.Forbid();
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using var cmd = TicketBatches.Command(conn, tx, "SELECT status,fulfill_mode FROM plugin_kunlun_waterstation.water_orders WHERE tenant_id=@tid AND id=@id FOR UPDATE", ("tid", repo.TenantId), ("id", orderId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Results.NotFound();
            var status = r.GetString(0);
            if (r.GetString(1) != "DELIVERY" || status is not ("PENDING" or "DISPATCHED")) throw new BusinessRuleException("当前订单不能接单");
            await r.CloseAsync();
            await TicketBatches.Exec(conn, tx, "UPDATE plugin_kunlun_waterstation.water_orders SET status='DISPATCHED' WHERE tenant_id=@tid AND id=@id", ct, ("tid", repo.TenantId), ("id", orderId));
            await tx.CommitAsync(ct);
            return Results.Ok(new { id = orderId, status = "DISPATCHED" });
        }).RequireAuthorization();

        // 1. 创建用水订单（员工代客登记；会员端只查记录，不能自助下单）- AC-04, AC-05, AC-15, AC-16
        api.MapPost("/orders", async (
            CreateWaterOrderRequest req,
            ClaimsPrincipal user,
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            var subjectType = user.FindFirstValue("subject_type");
            var actorName = user.FindFirstValue("display_name") ?? "未知操作人";

            if (subjectType == "MEMBER")
            {
                return Results.Json(new { error = "MEMBER_READ_ONLY", message = MemberReadOnly }, statusCode: 403);
            }
            else if (subjectType == "STAFF")
            {
                var perms = user.FindAll("perm").Select(c => c.Value).ToHashSet();
                if (!perms.Contains(KunlunPermissions.OrderCreate))
                {
                    return Results.Json(new { error = "FORBIDDEN_PERMISSION", message = "缺少代客下单权限 order.create（AC-16）" }, statusCode: 403);
                }
            }
            else
            {
                return Results.Unauthorized();
            }

            if (req.OrderQty <= 0 || string.IsNullOrWhiteSpace(req.IdempotencyKey))
            {
                return Results.BadRequest(new { error = "INVALID_ORDER", message = "订水数量必须大于 0 且必须提供幂等键" });
            }

            if (req.FulfillMode is not ("PICKUP" or "DELIVERY"))
                throw new BusinessRuleException("领取方式无效");
            var remark = Remarks.Normalize(req.Remark, Remarks.OrderMaxLength);

            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            await TicketBatches.LockRequest(conn, tx, orderRepo.TenantId, "order", req.IdempotencyKey, ct);
            // AC-05: 幂等键检查
            await using (var idemCmd = new NpgsqlCommand("""
                SELECT id, order_no, water_type, fulfill_mode, order_qty, reserved_qty, pickup_code, status, address_snapshot, member_id, remark
                FROM plugin_kunlun_waterstation.water_orders
                WHERE tenant_id = @tid AND idempotency_key = @key
                """, conn, tx))
            {
                idemCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                idemCmd.Parameters.AddWithValue("key", req.IdempotencyKey);
                await using var r = await idemCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    if (r.GetGuid(9) != req.MemberId || r.GetString(2) != req.WaterType || r.GetString(3) != req.FulfillMode || r.GetInt32(4) != req.OrderQty)
                        throw new BusinessRuleException("请求标识已用于其他水单", 409);
                    var existingResp = new
                    {
                        id = r.GetGuid(0),
                        orderNo = r.GetString(1),
                        waterType = r.GetString(2),
                        fulfillMode = r.GetString(3),
                        orderQty = r.GetInt32(4),
                        reservedQty = r.GetInt32(5),
                        pickupCode = r.IsDBNull(6) ? null : r.GetString(6),
                        status = r.GetString(7),
                        addressSnapshot = JsonDocument.Parse(r.GetString(8)).RootElement.Clone(),
                        remark = r.IsDBNull(10) ? null : r.GetString(10),
                        idempotentReplay = true
                    };
                    await r.CloseAsync();
                    await Accessories.CheckReplay(conn,tx,orderRepo.TenantId,existingResp.id,req.MemberId,req.Accessories,ct);
                    await tx.CommitAsync(ct);
                    return Results.Ok(existingResp);
                }
            }

            if (req.Accessories is not null && !user.HasClaim("perm", KunlunPermissions.AccessorySell))
                return Results.Forbid();
            var product = await WaterProducts.Read(conn, tx, orderRepo.TenantId, req.WaterType, ct);
            if (req.FulfillMode == "DELIVERY" && req.OrderQty < product.DeliveryMinimum)
                throw new BusinessRuleException($"{product.Name}免费配送，{product.DeliveryMinimum}{product.Unit}起送");
            var productSnapshot = new { waterLabel = product.Name, capacityLiters = product.CapacityLiters, deliveryMinimum = product.DeliveryMinimum, deliveryFee = product.DeliveryFee, containerType = product.ContainerType, containerId = product.ContainerId };

            // 锁定会员并校验水票可用余额 (AC-04: 严禁透支为负数)
            string memberName, memberPhone;
            await using (var mCmd = new NpgsqlCommand("""
                SELECT name, phone, status
                FROM plugin_kunlun_waterstation.members
                WHERE tenant_id = @tid AND id = @mid
                FOR UPDATE
                """, conn, tx))
            {
                mCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                mCmd.Parameters.AddWithValue("mid", req.MemberId);
                await using var r = await mCmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct))
                {
                    return Results.NotFound(new { error = "MEMBER_NOT_FOUND", message = "会员不存在" });
                }
                if (r.GetString(2) != "ACTIVE") throw new BusinessRuleException("会员已停用");
                memberName = r.GetString(0);
                memberPhone = r.GetString(1);
            }
            var (currentAvail, _) = await MemberTickets.Lock(conn, tx, orderRepo.TenantId, req.MemberId, req.WaterType, req.FulfillMode, ct);

            // 配送单使用会员地址簿中选定的地址（未指定时取默认地址）；自提单仅记录会员本人联系方式。
            var address = req.FulfillMode == "DELIVERY"
                ? await MemberAddresses.ForOrder(conn, tx, orderRepo.TenantId, req.MemberId, req.AddressId, ct)
                    ?? throw new BusinessRuleException("请先为会员添加收货地址后再预约配送")
                : null;

            if (currentAvail < req.OrderQty)
            {
                return Results.BadRequest(new
                {
                    error = "TICKET_INSUFFICIENT",
                    message = $"可用水票余额不足（当前可用 {currentAvail} 份，申请 {req.OrderQty} 份），系统禁止水票透支（AC-04）",
                    availableTickets = currentAvail,
                    requestedQty = req.OrderQty
                });
            }

            var (newAvail, newReserved) = await MemberTickets.Add(conn, tx, orderRepo.TenantId, req.MemberId, req.WaterType, req.FulfillMode, -req.OrderQty, req.OrderQty, ct);

            var orderId = Guid.NewGuid();
            var orderNo = await BusinessNumbers.OrderNo(conn, tx, ct);
            var pickupCode = req.FulfillMode == "PICKUP"
                ? Random.Shared.Next(100000, 999999).ToString()
                : null;

            var addressSnapshotJson = JsonSerializer.Serialize(new
            {
                addressId = address?.Id,
                contactName = address?.ContactName ?? memberName,
                contactPhone = address?.ContactPhone ?? memberPhone,
                location = address?.Location ?? "",
                doorNo = address?.DoorNo ?? "",
                address = address?.FullAddress ?? "",
                snapshotAt = DateTimeOffset.UtcNow
            });

            await using (var insCmd = new NpgsqlCommand("""
                INSERT INTO plugin_kunlun_waterstation.water_orders
                    (id, tenant_id, order_no, idempotency_key, member_id, water_type, fulfill_mode,
                     order_qty, reserved_qty, pickup_code, address_snapshot, appointment_slot,
                     status, created_by_type, created_by_name, product_snapshot, remark)
                VALUES
                    (@id, @tid, @no, @key, @mid, @wtype, @fmode,
                     @oqty, @rqty, @pcode, @snap::jsonb, @slot,
                     'PENDING', @ctype, @cname, @product::jsonb, @remark)
                """, conn, tx))
            {
                insCmd.Parameters.AddWithValue("id", orderId);
                insCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                insCmd.Parameters.AddWithValue("no", orderNo);
                insCmd.Parameters.AddWithValue("key", req.IdempotencyKey);
                insCmd.Parameters.AddWithValue("mid", req.MemberId);
                insCmd.Parameters.AddWithValue("wtype", req.WaterType);
                insCmd.Parameters.AddWithValue("fmode", req.FulfillMode);
                insCmd.Parameters.AddWithValue("oqty", req.OrderQty);
                insCmd.Parameters.AddWithValue("rqty", req.OrderQty);
                insCmd.Parameters.AddWithValue("pcode", (object?)pickupCode ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("snap", addressSnapshotJson);
                insCmd.Parameters.AddWithValue("slot", (object?)req.AppointmentSlot ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("ctype", subjectType);
                insCmd.Parameters.AddWithValue("cname", actorName);
                insCmd.Parameters.AddWithValue("product", JsonSerializer.Serialize(productSnapshot));
                insCmd.Parameters.AddWithValue("remark", (object?)remark ?? DBNull.Value);
                await insCmd.ExecuteNonQueryAsync(ct);
            }

            if (req.Accessories is { } basket)
                await Accessories.Create(conn,tx,orderRepo.TenantId,req.MemberId,orderId,basket,"order:"+req.IdempotencyKey,req.FulfillMode=="DELIVERY",actorName,ct);

            await TicketBatches.Reserve(conn, tx, orderRepo.TenantId, req.MemberId, req.WaterType, req.FulfillMode, orderId, req.OrderQty, ct);
            // 写入水票预占流水 ORDER_RESERVE
            await using (var lCmd = new NpgsqlCommand("""
                INSERT INTO plugin_kunlun_waterstation.ticket_ledgers
                    (tenant_id, ledger_no, member_id, water_type, fulfill_mode, change_type, delta_qty, balance_after, ref_no, operator_name)
                VALUES
                    (@tid, @lno, @mid, @wtype, @fmode, 'ORDER_RESERVE', @delta, @bal, @ref, @op)
                """, conn, tx))
            {
                lCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                lCmd.Parameters.AddWithValue("lno", $"TL-{orderNo}-RSV");
                lCmd.Parameters.AddWithValue("mid", req.MemberId);
                lCmd.Parameters.AddWithValue("wtype", req.WaterType);
                lCmd.Parameters.AddWithValue("fmode", req.FulfillMode);
                lCmd.Parameters.AddWithValue("delta", -req.OrderQty);
                lCmd.Parameters.AddWithValue("bal", newAvail);
                lCmd.Parameters.AddWithValue("ref", orderNo);
                lCmd.Parameters.AddWithValue("op", actorName);
                await lCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);

            return Results.Ok(new
            {
                id = orderId,
                orderNo,
                waterType = req.WaterType,
                fulfillMode = req.FulfillMode,
                orderQty = req.OrderQty,
                reservedQty = req.OrderQty,
                availableTicketsAfter = newAvail,
                reservedTicketsAfter = newReserved,
                pickupCode,
                status = "PENDING",
                addressSnapshot = JsonDocument.Parse(addressSnapshotJson).RootElement.Clone(),
                remark,
                idempotentReplay = false
            });
        }).RequireAuthorization();

        // 2. 查询订单列表 (AC-15: 会员仅看本人订单)，可按单号/联系人/地址、状态、领取方式、下单时间筛选并分页
        api.MapGet("/orders", async (
            Guid? memberId,
            string? status,
            string? pickupCode,
            string? q,
            string? mode,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? page,
            int? pageSize,
            ClaimsPrincipal user,
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            var subjectType = user.FindFirstValue("subject_type");
            var subStr = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");

            Guid? filterMemberId = memberId;
            if (subjectType == "MEMBER")
            {
                if (!Guid.TryParse(subStr, out var callerMemberId))
                    return Results.Unauthorized();
                if (memberId.HasValue && memberId.Value != callerMemberId)
                    return Results.Json(new { error = "FORBIDDEN_MEMBER_ISOLATION", message = "会员仅可查询本人订单（AC-15）" }, statusCode: 403);
                filterMemberId = callerMemberId;
            }

            await using var conn = await db.OpenConnectionAsync(ct);
            var showHoldings = subjectType == "STAFF" && (user.HasClaim("perm", KunlunPermissions.OrderAccept) || user.HasClaim("perm", KunlunPermissions.OrderFulfill));
            const string activeDelivery = "@showHoldings AND o.fulfill_mode='DELIVERY' AND o.status IN ('PENDING','DISPATCHED')";
            return await Paging.From(page, pageSize, legacyLimit: 50).Query(conn, $"""
                o.id, o.order_no, o.member_id, o.water_type, o.fulfill_mode, o.order_qty, o.reserved_qty,
                o.actual_qty, o.full_out_qty, o.empty_in_qty, o.pickup_code, o.address_snapshot,
                o.status, o.diff_reason, o.cancel_reason, o.created_at, o.product_snapshot, o.remark, o.override_reason,
                CASE WHEN s.id IS NOT NULL THEN json_build_object('id',s.id,'saleNo',s.sale_no,'items',s.items,'amount',s.amount,'status',s.status,'payMethod',s.pay_method)::text END,
                CASE WHEN {activeDelivery} THEN {ProductContainers.JsonOf("o", "member_id")} END,
                CASE WHEN {activeDelivery} THEN {DepositPool.OrderShortfall} END
                """, """
                plugin_kunlun_waterstation.water_orders o
                LEFT JOIN plugin_kunlun_waterstation.accessory_sales s ON s.order_id=o.id AND s.tenant_id=o.tenant_id
                WHERE o.tenant_id = @tid
                  AND (@mid IS NULL OR o.member_id = @mid)
                  AND (@st IS NULL OR o.status = @st)
                  AND (@pcode IS NULL OR o.pickup_code = @pcode)
                  AND (@mode IS NULL OR o.fulfill_mode = @mode)
                  AND (@from IS NULL OR o.created_at >= @from)
                  AND (@to IS NULL OR o.created_at < @to)
                  AND (@q IS NULL OR o.order_no ILIKE @q OR o.pickup_code ILIKE @q
                       OR o.address_snapshot->>'contactName' ILIKE @q OR o.address_snapshot->>'contactPhone' ILIKE @q
                       OR o.address_snapshot->>'address' ILIKE @q
                       OR EXISTS (SELECT 1 FROM plugin_kunlun_waterstation.members m
                                  WHERE m.tenant_id = o.tenant_id AND m.id = o.member_id AND (m.name ILIKE @q OR m.phone ILIKE @q)))
                """, "o.created_at DESC, o.id", p =>
            {
                p.AddWithValue("tid", orderRepo.TenantId);
                p.AddWithValue("showHoldings", showHoldings);
                p.Add(new NpgsqlParameter("mid", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)filterMemberId ?? DBNull.Value });
                p.Add(Paging.Text("st", status));
                p.Add(Paging.Text("pcode", pickupCode));
                p.Add(Paging.Text("mode", mode));
                p.Add(Paging.Time("from", from));
                p.Add(Paging.Time("to", to));
                p.Add(Paging.Like("q", q));
            }, r => new
            {
                id = r.GetGuid(0),
                orderNo = r.GetString(1),
                memberId = r.GetGuid(2),
                waterType = r.GetString(3),
                fulfillMode = r.GetString(4),
                orderQty = r.GetInt32(5),
                reservedQty = r.GetInt32(6),
                actualQty = r.IsDBNull(7) ? (int?)null : r.GetInt32(7),
                fullOutQty = r.IsDBNull(8) ? (int?)null : r.GetInt32(8),
                emptyInQty = r.IsDBNull(9) ? (int?)null : r.GetInt32(9),
                pickupCode = r.IsDBNull(10) ? null : r.GetString(10),
                addressSnapshot = JsonDocument.Parse(r.GetString(11)).RootElement.Clone(),
                status = r.GetString(12),
                diffReason = r.IsDBNull(13) ? null : r.GetString(13),
                cancelReason = r.IsDBNull(14) ? null : r.GetString(14),
                createdAt = r.GetDateTime(15),
                productSnapshot = r.IsDBNull(16) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(16)),
                remark = r.IsDBNull(17) ? null : r.GetString(17),
                accessorySale = r.IsDBNull(19) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(19)),
                overrideReason = r.IsDBNull(18) ? null : r.GetString(18),
                memberHoldings = r.IsDBNull(20) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(20)),
                memberDepositShortfall = r.IsDBNull(21) ? (decimal?)null : r.GetDecimal(21)
            }, ct);
        }).RequireAuthorization();

        // 3. 取消订单并原路释放预占水票 (AC-06)
        api.MapPost("/orders/{orderId:guid}/cancel", async (
            Guid orderId,
            CancelWaterOrderRequest req,
            ClaimsPrincipal user,
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            var subjectType = user.FindFirstValue("subject_type");
            var actorName = user.FindFirstValue("display_name") ?? "未知操作人";

            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            string orderNo, waterType, fulfillMode, status;
            Guid memberId;
            int reservedQty;

            await using (var oCmd = new NpgsqlCommand("""
                SELECT order_no, member_id, water_type, fulfill_mode, reserved_qty, status
                FROM plugin_kunlun_waterstation.water_orders
                WHERE tenant_id = @tid AND id = @oid
                FOR UPDATE
                """, conn, tx))
            {
                oCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                oCmd.Parameters.AddWithValue("oid", orderId);
                await using var r = await oCmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct))
                    return Results.NotFound(new { error = "ORDER_NOT_FOUND", message = "订单不存在" });

                orderNo = r.GetString(0);
                memberId = r.GetGuid(1);
                waterType = r.GetString(2);
                fulfillMode = r.GetString(3);
                reservedQty = r.GetInt32(4);
                status = r.GetString(5);
            }

            if (subjectType != "STAFF")
                return Results.Json(new { error = "MEMBER_READ_ONLY", message = MemberReadOnly }, statusCode: 403);

            if (status == "CANCELLED")
            {
                await tx.CommitAsync(ct);
                return Results.Ok(new { id = orderId, orderNo, status = "CANCELLED", idempotentReplay = true });
            }

            if (status != "PENDING" && status != "DISPATCHED")
            {
                return Results.BadRequest(new { error = "INVALID_ORDER_STATE", message = $"当前订单状态 {status} 不可取消" });
            }

            // Same lock order as every ticket change: member, balance, then batches.
            await TicketBatches.Exec(conn, tx, "SELECT 1 FROM plugin_kunlun_waterstation.members WHERE tenant_id=@tid AND id=@mid FOR UPDATE", ct, ("tid", orderRepo.TenantId), ("mid", memberId));
            var (newAvail, newReserved) = await MemberTickets.Add(conn, tx, orderRepo.TenantId, memberId, waterType, fulfillMode, reservedQty, -reservedQty, ct);

            await using (var uCmd = new NpgsqlCommand("""
                UPDATE plugin_kunlun_waterstation.water_orders
                SET status = 'CANCELLED',
                    reserved_qty = 0,
                    cancel_reason = @reason,
                    cancelled_at = NOW()
                WHERE tenant_id = @tid AND id = @oid
                """, conn, tx))
            {
                uCmd.Parameters.AddWithValue("reason", req.CancelReason ?? "用户/员工主动取消");
                uCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                uCmd.Parameters.AddWithValue("oid", orderId);
                await uCmd.ExecuteNonQueryAsync(ct);
            }

            await TicketBatches.Settle(conn, tx, orderId, 0, ct);
            // 写入水票释放流水 ORDER_RELEASE (AC-06)
            await using (var lCmd = new NpgsqlCommand("""
                INSERT INTO plugin_kunlun_waterstation.ticket_ledgers
                    (tenant_id, ledger_no, member_id, water_type, fulfill_mode, change_type, delta_qty, balance_after, ref_no, operator_name)
                VALUES
                    (@tid, @lno, @mid, @wtype, @fmode, 'ORDER_RELEASE', @delta, @bal, @ref, @op)
                """, conn, tx))
            {
                lCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
                lCmd.Parameters.AddWithValue("lno", $"TL-{orderNo}-REL");
                lCmd.Parameters.AddWithValue("mid", memberId);
                lCmd.Parameters.AddWithValue("wtype", waterType);
                lCmd.Parameters.AddWithValue("fmode", fulfillMode);
                lCmd.Parameters.AddWithValue("delta", reservedQty);
                lCmd.Parameters.AddWithValue("bal", newAvail);
                lCmd.Parameters.AddWithValue("ref", orderNo);
                lCmd.Parameters.AddWithValue("op", actorName);
                await lCmd.ExecuteNonQueryAsync(ct);
            }

            await TicketBatches.Exec(conn, tx, "UPDATE plugin_kunlun_waterstation.accessory_sales SET status='VOID' WHERE tenant_id=@tid AND order_id=@id AND status='PENDING'", ct, ("tid",orderRepo.TenantId),("id",orderId));
            await tx.CommitAsync(ct);

            return Results.Ok(new
            {
                id = orderId,
                orderNo,
                status = "CANCELLED",
                releasedTickets = reservedQty,
                availableTicketsAfter = newAvail,
                reservedTicketsAfter = newReserved
            });
        }).RequireAuthorization();

        // 4. 配送签收 / 门店自提核销 (AC-07, AC-08, AC-09, AC-10, AC-14, AC-20)
        api.MapPost("/orders/{orderId:guid}/fulfill", async (
            Guid orderId,
            FulfillWaterOrderRequest req,
            ClaimsPrincipal user,
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            var perms = user.FindAll("perm").Select(c => c.Value).ToHashSet();
            if (!perms.Contains(KunlunPermissions.OrderFulfill))
                return Results.Json(new { error = "FORBIDDEN_PERMISSION", message = "缺少订单核销/签收权限 order.fulfill（AC-16）" }, statusCode: 403);

            var operatorName = user.FindFirstValue("display_name") ?? "配送员/店员";
            return await ExecuteFulfillOrderAsync(orderId, null, req, operatorName, db, orderRepo, ct);
        }).RequireAuthorization();

        // 5. 门店 6 位自提码一键核销快捷端点
        api.MapPost("/orders/pickup-verify", async (
            VerifyPickupCodeRequest req,
            ClaimsPrincipal user,
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            var perms = user.FindAll("perm").Select(c => c.Value).ToHashSet();
            if (!perms.Contains(KunlunPermissions.OrderFulfill))
                return Results.Json(new { error = "FORBIDDEN_PERMISSION", message = "缺少自提核销权限 order.fulfill（AC-16）" }, statusCode: 403);

            var operatorName = user.FindFirstValue(ClaimTypes.Name) ?? "店员";
            var fulfillReq = new FulfillWaterOrderRequest(req.ActualQty, req.FullOutN, req.EmptyInM, req.PickupCode, req.DiffReason,
                DamagedQty: req.DamagedQty, DamageCompensated: req.DamageCompensated, DamageReason: req.DamageReason);
            return await ExecuteFulfillOrderAsync(null, req.PickupCode, fulfillReq, operatorName, db, orderRepo, ct);
        }).RequireAuthorization();

        // 6. 容器库存与低库存预警查询 (AC-19, AC-20)：每种桶袋三个数——店里、客户手里、累计报废；现存总量 = 店里 + 客户手里 + 待确认报废
        api.MapGet("/containers/summary", async (
            NpgsqlDataSource db,
            KunlunOrderRepository orderRepo,
            CancellationToken ct) =>
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT container_type, unit_deposit, total_qty, in_station_qty, with_customers_qty, member_held_qty, damaged_qty, scrapped_qty,
                       warn_threshold, counted_at
                FROM plugin_kunlun_waterstation.container_configs
                WHERE tenant_id = @tid
                ORDER BY container_type
                """, conn);
            cmd.Parameters.AddWithValue("tid", orderRepo.TenantId);

            var list = new List<object>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var total = r.GetInt32(2);
                var inStation = r.GetInt32(3);
                var withCustomers = r.GetInt32(4);
                var damaged = r.GetInt32(6);
                var threshold = r.GetInt32(8);

                list.Add(new
                {
                    containerType = r.GetString(0),
                    unitDeposit = r.GetDecimal(1),
                    totalQty = total,
                    inStationQty = inStation,
                    withCustomersQty = withCustomers,
                    memberHeldQty = r.GetInt32(5),
                    damagedQty = damaged,
                    scrappedQty = r.GetInt32(7),
                    warnThreshold = threshold,
                    countedAt = r.IsDBNull(9) ? (DateTime?)null : r.GetDateTime(9),
                    identityValid = total == (long)inStation + withCustomers + damaged,
                    lowStockWarning = inStation < threshold
                });
            }
            return Results.Ok(list);
        }).RequireAuthorization();
    }

    private static async Task<IResult> ExecuteFulfillOrderAsync(
        Guid? orderId,
        string? lookupPickupCode,
        FulfillWaterOrderRequest req,
        string operatorName,
        NpgsqlDataSource db,
        KunlunOrderRepository orderRepo,
        CancellationToken ct)
    {
        if (req.ActualQty <= 0 || req.FullOutN < 0 || req.EmptyInM < 0)
        {
            return Results.BadRequest(new { error = "INVALID_FULFILL_QTY", message = "实送数量必须大于 0，发出/收回容器数不能为负数" });
        }
        var damageReason = req.DamageReason?.Trim();
        if (req.DamagedQty is < 0 or > 10000)
            return Results.BadRequest(new { error = "INVALID_DAMAGE_QTY", message = "损坏个数无效" });
        if (req.DamagedQty > 0 && req.DamageCompensated is null)
            return Results.BadRequest(new { error = "DAMAGE_COMPENSATION_REQUIRED", message = "有损坏的桶袋要选顾客赔不赔" });
        if (req.DamagedQty > 0 && req.DamageCompensated == false && (string.IsNullOrEmpty(damageReason) || damageReason.Length > 200))
            return Results.BadRequest(new { error = "DAMAGE_REASON_REQUIRED", message = "损坏的桶袋不赔付，要写上原因（200 字以内）" });

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid resolvedOrderId;
        string orderNo, waterType, fulfillMode, status;
        string? storedPickupCode;
        Guid memberId;
        int orderQty, reservedQty;

        var whereClause = orderId.HasValue
            ? "tenant_id = @tid AND id = @oid"
            : "tenant_id = @tid AND pickup_code = @pcode AND status = 'PENDING'";

        await using (var oCmd = new NpgsqlCommand($"""
            SELECT id, order_no, member_id, water_type, fulfill_mode, order_qty, reserved_qty, pickup_code, status
            FROM plugin_kunlun_waterstation.water_orders
            WHERE {whereClause}
            FOR UPDATE
            """, conn, tx))
        {
            oCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
            if (orderId.HasValue)
                oCmd.Parameters.AddWithValue("oid", orderId.Value);
            else
                oCmd.Parameters.AddWithValue("pcode", lookupPickupCode ?? "");

            await using var r = await oCmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                return Results.NotFound(new { error = "ORDER_NOT_FOUND", message = "未找到待核销的订单或自提码无效" });

            resolvedOrderId = r.GetGuid(0);
            orderNo = r.GetString(1);
            memberId = r.GetGuid(2);
            waterType = r.GetString(3);
            fulfillMode = r.GetString(4);
            orderQty = r.GetInt32(5);
            reservedQty = r.GetInt32(6);
            storedPickupCode = r.IsDBNull(7) ? null : r.GetString(7);
            status = r.GetString(8);
        }

        if (status == "COMPLETED")
        {
            await tx.CommitAsync(ct);
            return Results.Ok(new { id = resolvedOrderId, orderNo, status = "COMPLETED", idempotentReplay = true });
        }

        if (status != "PENDING" && status != "DISPATCHED")
        {
            return Results.BadRequest(new { error = "INVALID_ORDER_STATE", message = $"订单当前状态 {status} 不可核销" });
        }

        if (fulfillMode == "PICKUP" && !string.IsNullOrWhiteSpace(req.PickupCode) && req.PickupCode != storedPickupCode)
        {
            return Results.BadRequest(new { error = "INVALID_PICKUP_CODE", message = "6 位自提核销码不匹配" });
        }

        // AC-14: 实送数量与下单数量不一致时必须填写原因
        if (req.ActualQty != orderQty && string.IsNullOrWhiteSpace(req.DiffReason))
        {
            return Results.BadRequest(new
            {
                error = "DIFF_REASON_REQUIRED",
                message = "实送/实提数量与下单数量不一致时，必须填写差异原因（AC-14）"
            });
        }

        if (req.DamagedQty > req.EmptyInM)
            return Results.BadRequest(new { error = "INVALID_DAMAGE_QTY", message = "破损数量不能超过本次收回的空桶袋数量" });
        await TicketBatches.LockMember(conn, tx, orderRepo.TenantId, memberId, ct);
        var product = await WaterProducts.Read(conn, tx, orderRepo.TenantId, waterType, ct);
        var containerType = product.ContainerId;
        var unit = product.Unit; // 桶 or 袋: messages name the container this water actually travels in
        var currentHeld = await ProductContainers.Held(conn, tx, orderRepo.TenantId, memberId, containerType, ct);
        await using var depositCmd = TicketBatches.Command(conn, tx, "SELECT deposit_amount FROM plugin_kunlun_waterstation.members WHERE tenant_id=@tid AND id=@mid", ("tid", orderRepo.TenantId), ("mid", memberId));
        var depositAmount = (decimal)(await depositCmd.ExecuteScalarAsync(ct))!;
        var (currentAvail, _) = await MemberTickets.Lock(conn, tx, orderRepo.TenantId, memberId, waterType, fulfillMode, ct);

        // AC-04 & AC-14: 计算实送数量与预占数量的差额 (actual_qty - reserved_qty)
        var extraNeeded = req.ActualQty - reservedQty;
        if (extraNeeded > currentAvail)
        {
            return Results.BadRequest(new
            {
                error = "TICKET_INSUFFICIENT_FOR_DIFF",
                message = $"实送 {req.ActualQty} 份超出预占 {reservedQty} 份，需补扣 {extraNeeded} 份水票，但当前可用水票仅 {currentAvail} 份，禁止透支（AC-04, AC-14）",
                availableTickets = currentAvail,
                reservedTickets = reservedQty,
                actualQty = req.ActualQty
            });
        }

        // 计算容器净变动 (N 出 - M 入) 与押金覆盖额度 (AC-08, AC-09, AC-10)
        var deltaHeld = req.FullOutN - req.EmptyInM;
        var newHeld = currentHeld + deltaHeld;
        if (newHeld < 0)
        {
            return Results.BadRequest(new
            {
                error = "INVALID_CONTAINER_RETURN",
                message = $"收回空{unit}数 ({req.EmptyInM}) 超出会员当前持有与本次发出总和 ({currentHeld + req.FullOutN})"
            });
        }

        var pool = await DepositPool.Read(conn, tx, orderRepo.TenantId, memberId, ct);
        var required = pool.Required + deltaHeld * product.UnitDeposit;
        var shortfall = Math.Max(0, required - pool.Available - pool.PendingCollect);
        // Older clients show an approximate count. Account-wide amounts are authoritative.
        var missingUnits = (int)Math.Min(newHeld, decimal.Ceiling(shortfall / product.UnitDeposit));
        var coveredDepositQty = newHeld - missingUnits;
        var handoverNote = req.OverrideReason?.Trim();
        if (handoverNote is { Length: > 500 }) return Results.BadRequest(new { error = "HANDOVER_NOTE_TOO_LONG", message = "交付备注请写在 500 字以内" });
        if (string.IsNullOrEmpty(handoverNote))
        {
            var notes = new List<string>();
            if (shortfall > 0) notes.Add($"交付后押金还差 ¥{Money.Text(shortfall)}");
            if (req.DamagedQty > 0) notes.Add($"损坏 {req.DamagedQty} 个{unit}，{(req.DamageCompensated == true ? "已赔付" : $"未赔付（{damageReason}）")}");
            handoverNote = string.Join("；", notes);
        }

        if (extraNeeded > 0) await TicketBatches.Reserve(conn, tx, orderRepo.TenantId, memberId, waterType, fulfillMode, resolvedOrderId, extraNeeded, ct);
        await TicketBatches.Settle(conn, tx, resolvedOrderId, req.ActualQty, ct);

        // 更新会员水票（释放多余预占或扣减补差；实送少于下单时自动加回可用）与持有容器数（AC-10: 退桶不自动退押金，deposit_amount 保持不变）
        var (newAvail, newReserved) = await MemberTickets.Add(conn, tx, orderRepo.TenantId, memberId, waterType, fulfillMode, -extraNeeded, -reservedQty, ct);

        await ProductContainers.SetHeld(conn, tx, orderRepo.TenantId, memberId, containerType, newHeld, ct);

        // 更新容器库存 (AC-20: 店里 - deltaHeld, 客户手里与会员名下 + deltaHeld)；店里的数是手记的，记到 0 为止，不拦截交付
        if (!await ContainerInventory.MoveToMembers(conn, tx, orderRepo.TenantId, containerType, deltaHeld, ct, req.DamagedQty))
            throw new BusinessRuleException("会员持有桶袋的汇总需要核对，请联系管理员");

        // 更新订单状态为 COMPLETED
        await using (var uOrdCmd = new NpgsqlCommand("""
            UPDATE plugin_kunlun_waterstation.water_orders
            SET status = 'COMPLETED',
                reserved_qty = 0,
                actual_qty = @actual,
                full_out_qty = @outN,
                empty_in_qty = @inM,
                diff_reason = @diff,
                override_reason = @ovr, handover_damage_qty=@damaged, damage_compensated=@compensated, damage_reason=@damageReason,
                fulfilled_by_name = @op,
                completed_at = NOW()
            WHERE tenant_id = @tid AND id = @oid
            """, conn, tx))
        {
            uOrdCmd.Parameters.AddWithValue("damaged", req.DamagedQty);
            uOrdCmd.Parameters.AddWithValue("compensated", (object?)req.DamageCompensated ?? DBNull.Value);
            uOrdCmd.Parameters.AddWithValue("damageReason", (object?)damageReason ?? DBNull.Value);
            uOrdCmd.Parameters.AddWithValue("actual", req.ActualQty);
            uOrdCmd.Parameters.AddWithValue("outN", req.FullOutN);
            uOrdCmd.Parameters.AddWithValue("inM", req.EmptyInM);
            uOrdCmd.Parameters.AddWithValue("diff", (object?)req.DiffReason ?? DBNull.Value);
            uOrdCmd.Parameters.AddWithValue("ovr", (object?)handoverNote ?? DBNull.Value);
            uOrdCmd.Parameters.AddWithValue("op", operatorName);
            uOrdCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
            uOrdCmd.Parameters.AddWithValue("oid", resolvedOrderId);
            await uOrdCmd.ExecuteNonQueryAsync(ct);
        }

        // 写入水票结算流水 (AC-07, AC-14)
        if (extraNeeded != 0)
        {
            var diffChangeType = extraNeeded < 0 ? "ORDER_DIFF_RELEASE" : "ORDER_DIFF_DEDUCT";
            await using var diffCmd = new NpgsqlCommand("""
                INSERT INTO plugin_kunlun_waterstation.ticket_ledgers
                    (tenant_id, ledger_no, member_id, water_type, fulfill_mode, change_type, delta_qty, balance_after, ref_no, operator_name)
                VALUES
                    (@tid, @lno, @mid, @wtype, @fmode, @ctype, @delta, @bal, @ref, @op)
                """, conn, tx);
            diffCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
            diffCmd.Parameters.AddWithValue("lno", $"TL-{orderNo}-DIF");
            diffCmd.Parameters.AddWithValue("mid", memberId);
            diffCmd.Parameters.AddWithValue("wtype", waterType);
            diffCmd.Parameters.AddWithValue("fmode", fulfillMode);
            diffCmd.Parameters.AddWithValue("ctype", diffChangeType);
            diffCmd.Parameters.AddWithValue("delta", -extraNeeded);
            diffCmd.Parameters.AddWithValue("bal", newAvail);
            diffCmd.Parameters.AddWithValue("ref", orderNo);
            diffCmd.Parameters.AddWithValue("op", operatorName);
            await diffCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var conCmd = new NpgsqlCommand("""
            INSERT INTO plugin_kunlun_waterstation.ticket_ledgers
                (tenant_id, ledger_no, member_id, water_type, fulfill_mode, change_type, delta_qty, balance_after, ref_no, operator_name)
            VALUES
                (@tid, @lno, @mid, @wtype, @fmode, 'ORDER_CONSUME', @delta, @bal, @ref, @op)
            """, conn, tx))
        {
            conCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
            conCmd.Parameters.AddWithValue("lno", $"TL-{orderNo}-FIN");
            conCmd.Parameters.AddWithValue("mid", memberId);
            conCmd.Parameters.AddWithValue("wtype", waterType);
            conCmd.Parameters.AddWithValue("fmode", fulfillMode);
            conCmd.Parameters.AddWithValue("delta", -req.ActualQty);
            conCmd.Parameters.AddWithValue("bal", newAvail);
            conCmd.Parameters.AddWithValue("ref", orderNo);
            conCmd.Parameters.AddWithValue("op", operatorName);
            await conCmd.ExecuteNonQueryAsync(ct);
        }

        // 写入容器流转台账 container_ledgers
        await using (var clCmd = new NpgsqlCommand("""
            INSERT INTO plugin_kunlun_waterstation.container_ledgers
                (tenant_id, ledger_no, member_id, container_type, order_no, full_out_qty, empty_in_qty,
                 delta_held, held_after, covered_deposit_qty_after, operator_name, remark)
            VALUES
                (@tid, @lno, @mid, @ctype, @ono, @outN, @inM, @delta, @held, @cov, @op, @rmk)
            """, conn, tx))
        {
            clCmd.Parameters.AddWithValue("tid", orderRepo.TenantId);
            clCmd.Parameters.AddWithValue("lno", $"CL-{orderNo}");
            clCmd.Parameters.AddWithValue("mid", memberId);
            clCmd.Parameters.AddWithValue("ctype", containerType);
            clCmd.Parameters.AddWithValue("ono", orderNo);
            clCmd.Parameters.AddWithValue("outN", req.FullOutN);
            clCmd.Parameters.AddWithValue("inM", req.EmptyInM);
            clCmd.Parameters.AddWithValue("delta", deltaHeld);
            clCmd.Parameters.AddWithValue("held", newHeld);
            clCmd.Parameters.AddWithValue("cov", coveredDepositQty);
            clCmd.Parameters.AddWithValue("op", operatorName);
            var ledgerRemark = string.Join("；", new[] { req.DiffReason, handoverNote }.Where(text => !string.IsNullOrWhiteSpace(text)));
            clCmd.Parameters.AddWithValue("rmk", ledgerRemark.Length > 0 ? ledgerRemark : "正常履约交接");
            await clCmd.ExecuteNonQueryAsync(ct);
        }

        if (req.DamagedQty > 0)
            await ContainerCirculation.RecordHandoverDamage(conn, tx, orderRepo.TenantId, memberId, containerType, req.DamagedQty,
                damageReason is { Length: > 0 } ? damageReason : "交付时收回破损桶袋", orderNo, operatorName, req.DamageCompensated == true, ct);

        // 损坏不赔付：审核开关打开时等管理员批准，关掉就记一条已通过的；都不动账，交付备注里也写着。
        string? damageRequestNo = null, damageReviewStatus = null;
        if (req.DamagedQty > 0 && req.DamageCompensated == false)
        {
            var reviewed = (await ReviewSettings.Read(conn, tx, orderRepo.TenantId, ct)).DamageReview;
            (damageRequestNo, damageReviewStatus) = await RefundRequests.RequestDamage(conn, tx, orderRepo.TenantId, memberId, containerType, req.DamagedQty,
                damageReason!, orderNo, resolvedOrderId, operatorName, reviewed, ct);
        }

        await tx.CommitAsync(ct);

        return Results.Ok(new
        {
            id = resolvedOrderId,
            orderNo,
            status = "COMPLETED",
            orderQty,
            actualQty = req.ActualQty,
            fullOutN = req.FullOutN,
            emptyInM = req.EmptyInM,
            deltaHeld,
            heldAfter = newHeld,
            coveredDepositQty,
            owedDepositQty = missingUnits, owedDepositAmount = shortfall,
            depositAmountUnchanged = depositAmount,
            availableTicketsAfter = newAvail,
            reservedTicketsAfter = newReserved,
            damageRequestNo,
            damageReviewStatus
        });
    }
}
