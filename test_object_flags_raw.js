console.log((function(){
    var o = {a:1,b:2,c:3};
    return 'flags=' + $obj_get_prop_flags(o, 'a') +
        ' keys=' + $obj_keys_enum(o).length +
        ' a=' + o.a;
})());
