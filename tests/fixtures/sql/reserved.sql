-- Names that were free in Firebird 2.0 and became reserved words later. Everything keeps running after an
-- upgrade, but the code cannot be compiled again.
create table t (id integer not null primary key, over integer, offset integer, boolean integer, constraint ck_over check (over > 0));
create view v_offset (a) as select offset from t;
set term ^;
create trigger tr_bool for t active before insert as begin new.boolean = 1; end^
create procedure p_over returns (x integer) as begin for select over from t into :x do suspend; end^
create procedure p_fine returns (x integer) as begin x = 1; suspend; end^
set term ;^
insert into t (id, over, offset) values (1, 7, 8);
commit;
