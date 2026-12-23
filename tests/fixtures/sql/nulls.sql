-- A NOT NULL column added to a table that already had rows: the old rows hold NULL, which a restore refuses.
create table t (id integer not null primary key, name varchar(20));
commit;
insert into t values (1, 'a');
insert into t values (2, 'b');
commit;
alter table t add must integer not null;
commit;
insert into t values (3, 'c', 3);
commit;
