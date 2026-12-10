-- ---------------------------------------------------------------------------
-- 0067. A conversion can carry a remark.
--
-- WHY (10 Dec 2026)
--     The conversion form has a Remark field. convert_stock had nowhere to put it, and the app may
--     not edit a movement afterwards (stock_movement has no update policy), so it has to be written
--     with the conversion itself.
--
-- WHAT IT CHANGES: convert_stock takes p_remark (optional) and stores it as the reason on both
-- halves, Conversion out and Conversion in. The stock arithmetic, checks, cost and permissions are
-- 0023's, unchanged. An app that does not send a remark works exactly as before.
-- The function is dropped and recreated, not overloaded: two versions would make every call that
-- leaves the remark out ambiguous.
-- No row is edited. One transaction. Every check at the end must read 'ok'.
-- UNDO: drop function public.convert_stock(bigint, bigint, bigint, bigint, numeric, numeric, date, uuid, text); then re-run 0023
--       and the two convert_stock revokes in 0031.
-- ---------------------------------------------------------------------------
begin;

drop function if exists public.convert_stock(bigint, bigint, bigint, bigint, numeric, numeric, date, uuid);
drop function if exists public.convert_stock(bigint, bigint, bigint, bigint, numeric, numeric, date, uuid, text);

create function public.convert_stock(
    p_from_grade_id bigint,
    p_from_size_id  bigint,
    p_to_grade_id   bigint,
    p_to_size_id    bigint,
    p_weight_ct     numeric,
    p_price_per_ct  numeric default null,
    p_date          date    default current_date,
    p_client_ref    uuid    default null,
    p_remark        text    default null
)
returns jsonb
language plpgsql
as $$
declare
    v_warning text;
    v_price   numeric;
    v_from    text;
begin
    if p_weight_ct is null or p_weight_ct <= 0 then
        raise exception 'Conversion weight must be greater than zero';
    end if;

    if p_from_grade_id = p_to_grade_id and p_from_size_id = p_to_size_id then
        raise exception 'Cannot convert a parcel into itself';
    end if;

    -- Explicit zero is a mistake, not a price. Blank means "unchanged", which is
    -- handled below; typing 0 says the carats are worth nothing, and they are not.
    if p_price_per_ct is not null and p_price_per_ct <= 0 then
        raise exception 'A conversion price of % is not valid. Leave it blank to carry the source bucket''s cost, or enter what the carats are worth.',
            p_price_per_ct;
    end if;

    v_warning := public.assert_stock(p_from_grade_id, p_from_size_id, p_weight_ct);

    if p_price_per_ct is null then
        select nullif(avg_cost, 0), grade_code || ' x ' || size_code
          into v_price, v_from
          from public.v_stock_position
         where grade_id = p_from_grade_id and size_id = p_from_size_id;

        if v_price is null then
            raise exception 'No cost is recorded for %, so there is nothing for this conversion to carry. Enter a price per carat.',
                coalesce(v_from, 'that bucket');
        end if;
    else
        v_price := p_price_per_ct;
    end if;

    insert into public.stock_movement
        (movement_date, grade_id, size_id, movement_type, weight_ct, price_per_ct,
         ref_type, counterparty_grade_id, created_by, client_ref, reason)
    values
        (p_date, p_from_grade_id, p_from_size_id, 'CONVERT_OUT', p_weight_ct,
         v_price, 'conversion', p_to_grade_id, auth.uid(), p_client_ref, nullif(btrim(p_remark), '')),
        (p_date, p_to_grade_id, p_to_size_id, 'CONVERT_IN', p_weight_ct,
         v_price, 'conversion', p_from_grade_id, auth.uid(), null, nullif(btrim(p_remark), ''));

    return jsonb_build_object('ok', true, 'warning', v_warning, 'price_per_ct', v_price);
end;
$$;

revoke execute on function public.convert_stock(bigint, bigint, bigint, bigint, numeric, numeric, date, uuid, text) from public, anon;
grant  execute on function public.convert_stock(bigint, bigint, bigint, bigint, numeric, numeric, date, uuid, text) to authenticated, service_role;

-- PostgREST keeps its own list of functions; without this it can go on looking for the old one.
notify pgrst, 'reload schema';

select '0067 one convert_stock, with a remark' as check,
       case when (select count(*) from pg_proc where pronamespace = 'public'::regnamespace and proname = 'convert_stock') = 1
             and to_regprocedure('public.convert_stock(bigint,bigint,bigint,bigint,numeric,numeric,date,uuid,text)') is not null
            then 'ok' else 'FAILED' end as result
union all
select '0067 signed-in accounts only',
       case when has_function_privilege('authenticated', 'public.convert_stock(bigint,bigint,bigint,bigint,numeric,numeric,date,uuid,text)', 'execute')
             and not has_function_privilege('anon', 'public.convert_stock(bigint,bigint,bigint,bigint,numeric,numeric,date,uuid,text)', 'execute')
            then 'ok' else 'FAILED' end;

commit;
