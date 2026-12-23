-- dialect: 1
-- A dialect 1 database: DATE holds a time, and large numerics are doubles.
create table t (id integer not null primary key, amount numeric(15,2), happened date, txt varchar(10));
set term ^;
create procedure p_sum returns (s numeric(15,2)) as begin select sum(amount) from t into :s; suspend; end^
set term ;^
insert into t values (1, 1234567890123.45, '1999-12-31 23:59:59', "quoted");
insert into t values (2, 0.1, null, 'plain');
commit;
