-- What state machines keep, and which host may use it. These tables hold the current state, not records: the runtime role changes them.

-- A root state machine with all it invoked, open for one host: the one that was allowed to open it last.
create table tree (
	tenant_id  text    not null check (char_length(tenant_id) between 1 and 128),
	root_id    text    not null check (char_length(root_id) between 1 and 512),
	-- The id of the tree: an earlier tree with the same root had another one.
	tree_id    uuid    not null,
	host       text    not null check (char_length(host) between 1 and 128),
	-- A new one with each change of the row: an answer to an older question does not change it.
	version    uuid    not null default gen_random_uuid(),
	primary key (tenant_id, root_id)
);

-- The state machines of a tree, the root among them.
create table machine (
	tenant_id   text not null,
	session_id  text not null check (char_length(session_id) between 1 and 512),
	root_id     text not null,
	primary key (tenant_id, session_id),
	foreign key (tenant_id, root_id) references tree (tenant_id, root_id) on delete cascade
);

create index machine_by_tree on machine (tenant_id, root_id);

-- A storage of a state machine.
create table storage (
	id           bigint generated always as identity primary key,
	tenant_id    text   not null,
	session_id   text   not null,
	key          text   not null check (char_length(key) between 1 and 64),
	-- The last check point.
	check_point  uuid   not null,
	unique (tenant_id, session_id, key),
	foreign key (tenant_id, session_id) references machine (tenant_id, session_id) on delete cascade
);

-- The pairs of a storage. The content is the host's: the service does not read it. A value is overwritten in place, so a page
-- has room for its next version.
create table pair (
	storage_id  bigint not null references storage (id) on delete cascade,
	name        bytea  not null check (octet_length(name) between 1 and 2048),
	value       bytea  not null check (octet_length(value) > 0),
	primary key (storage_id, name)
) with (fillfactor = 80);
