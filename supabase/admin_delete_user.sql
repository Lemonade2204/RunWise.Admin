-- RunWise admin: permanently delete a user account and all of its data.
-- Run once in the Supabase dashboard: SQL Editor → New query → paste → Run.
-- The admin site's "Delete account" button calls this function.
--
-- Everything happens in one transaction: if any step fails, nothing is deleted.
--
-- What happens to Run Together challenges:
--   * Challenges the user hosts go to the member who joined next, so the group keeps going
--     (their runs and standings are untouched). A challenge with nobody else left is deleted.
--   * Challenges the user only joined: they drop out of the standings and the summary.

create or replace function public.admin_delete_user(p_user uuid)
returns void
language plpgsql security definer set search_path = public
as $$
declare
    c record;
    next_host uuid;
begin
    if not exists (select 1 from auth.users where id = p_user) then
        raise exception 'This user doesn''t exist (any more).';
    end if;
    if exists (select 1 from public.admins where user_id = p_user) then
        raise exception 'This account is an admin. Remove it from the admins table first.';
    end if;

    -- Hand over the challenges they host
    for c in select id, opponent_id from public.challenges where creator_id = p_user loop
        select m.user_id into next_host
        from public.challenge_members m
        where m.challenge_id = c.id and m.user_id <> p_user and m.left_at is null
        order by m.joined_at
        limit 1;

        if next_host is null then
            delete from public.challenges where id = c.id;
        else
            update public.challenges
            set creator_id = next_host,
                -- opponent_id is the old 1-vs-1 column; it can't equal the host
                opponent_id = case when opponent_id = next_host then null else opponent_id end
            where id = c.id;
        end if;
    end loop;

    -- Old 1-vs-1 column: clear it so the challenge itself isn't deleted along with the user
    update public.challenges set opponent_id = null where opponent_id = p_user;
    delete from public.challenge_members where user_id = p_user;

    -- Their own data
    delete from public.runs              where user_id = p_user;
    delete from public.meals             where user_id = p_user;
    delete from public.calorie_summaries where user_id = p_user;
    delete from public.training_plans    where user_id = p_user;
    delete from public.profiles          where id = p_user;

    -- Finally the account itself (sign-in identities and sessions go with it)
    delete from auth.users where id = p_user;
end;
$$;

-- Only the admin site's server (secret key = service_role) may call it, never the app
revoke all on function public.admin_delete_user(uuid) from public, anon, authenticated;
grant execute on function public.admin_delete_user(uuid) to service_role;
