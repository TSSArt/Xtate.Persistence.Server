-- What state machines keep. These tables hold the current state, not records: the runtime role changes them.

create table storage (
	id           bigint      generated always as identity primary key,
	-- Empty: the application names no tenant.
	tenant_id    text        not null check (char_length(tenant_id) <= 128),
	partition    text        not null check (char_length(partition) between 1 and 576),
	-- Empty: the storage is in the partition itself.
	section      text        not null check (char_length(section) <= 512),
	key          text        not null check (char_length(key) between 1 and 64),
	-- The last check point.
	check_point  uuid        not null,
	created_at   timestamptz not null default now(),
	-- When the last check point was written. A state machine that waits writes nothing: an old one is no sign that nobody needs it.
	updated_at   timestamptz not null default now(),
	unique (tenant_id, partition, section, key)
);

-- The pairs of a storage. The content is the host's: the service does not read it. A value is overwritten in place, so a page
-- has room for its next version.
create table pair (
	storage_id  bigint not null references storage (id) on delete cascade,
	name        bytea  not null check (octet_length(name) between 1 and 2048),
	value       bytea  not null check (octet_length(value) > 0),
	primary key (storage_id, name)
) with (fillfactor = 80);
