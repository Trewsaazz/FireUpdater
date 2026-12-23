-- Functions from the old ib_udf and fbudf libraries, a third-party one, and one whose name matches a standard
-- function but which comes from another library.
declare external function strlen cstring(32767) returns integer by value entry_point 'IB_UDF_strlen' module_name 'ib_udf';
declare external function rtrim cstring(255) returns cstring(255) free_it entry_point 'IB_UDF_rtrim' module_name 'ib_udf';
declare external function mi_funcion double precision returns double precision by value entry_point 'IB_UDF_abs' module_name 'ib_udf';
declare external function truncate double precision returns double precision by value entry_point 'IB_UDF_floor' module_name 'ib_udf';
create table t (id integer not null primary key, name varchar(20), len computed by (strlen(name)));
create view v_len (id, len) as select id, strlen(rtrim(name)) from t;
create index ix_len on t computed by (strlen(name));
set term ^;
create procedure p_tercero returns (x integer) as
begin
    x = mi_funcion(1) + truncate(2);
    suspend;
end^
set term ;^
insert into t (id, name) values (1, 'abc');
insert into t (id, name) values (2, null);
commit;
-- The code above only compiles with a library that exists, so these two are moved to 'terceros' afterwards.
update rdb$functions set rdb$module_name = 'terceros' where rdb$function_name in ('MI_FUNCION', 'TRUNCATE');
commit;
